using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Forum.Data;
using ForumWebAPI.Model;
using ForumWebAPI.Data.Repositories;
using Microsoft.AspNetCore.Authorization;
using ForumWebAPI.Extensions;
using ForumWebAPI.Services;
using Microsoft.Extensions.Hosting;
using Azure.Core;
using System.ComponentModel.DataAnnotations;
using CloudinaryDotNet;
using Microsoft.AspNetCore.RateLimiting;

namespace ForumWebAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class PostsController : ControllerBase
    {
        private readonly ISoftDeleteRepository<Post> _postRepository;
        private readonly IBanService _banService;
        private readonly IRepository<Subforum> _subforumRepository;
        private readonly IModerationService _moderationService;
        private readonly IHardDeleteRepository<Vote> _voteRepository;

        public PostsController(ISoftDeleteRepository<Post> postRepository, 
            IBanService banService, IRepository<Subforum> subforumRepository, 
            IModerationService moderationService, IHardDeleteRepository<Vote> voteRepository)
        {
            _postRepository = postRepository;
            _banService = banService;
            _subforumRepository = subforumRepository;
            _moderationService = moderationService;
            _voteRepository = voteRepository;
        }

        public class CreatePostRequest
        {
            [Required]
            public int SubforumId { get; set; }
            [Required]
            public string Title { get; set; } = string.Empty;
            [Required]
            public string Content { get; set; } = string.Empty;
            public int? TagId { get; set; }
            public List<string> ImageUrls { get; set; } = new();
        }

        [HttpPost]
        [EnableRateLimiting("posts-spam-protection")]
        public IActionResult Create([FromBody] CreatePostRequest request)
        {
            if (request == null)
            {
                return BadRequest();
            }

            var userId = User.GetUserId();

            if (_banService.IsBanned(userId, request.SubforumId))
            {
                return StatusCode(403, "You are banned in this subforum");
            }

            var subforum = _subforumRepository.Get(request.SubforumId);
            if (subforum == null) return NotFound("Subforum not found");

            var isDuplicate = _postRepository.Get()
                .Any(c => c.AuthorId == userId
               && c.Content == request.Content.Trim()
               && c.CreationDate > DateTime.UtcNow.AddSeconds(-10));

            if (isDuplicate)
            {
                return BadRequest();
            }

            var post = new Post
            {
                SubforumId = request.SubforumId,
                Title = request.Title.Trim(),
                Content = request.Content.Trim(),
                AuthorId = userId,
                CreationDate = DateTime.UtcNow,
                Rating = 0,
                TagId = request.TagId,
                IsPinned = false,
                IsClosed = false,
                IsDeleted = false,
            };

            if (request.ImageUrls != null)
            {
                foreach (var url in request.ImageUrls)
                {
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        post.Images.Add(new PostImage { ImageUrl = url.Trim() });
                    }
                }
            }

            if (User.IsModeratorOf(request.SubforumId))
            {
                post.ModerationStatus = ModerationStatus.Approved;
            }
            else
            {
                post.ModerationStatus = _moderationService.CheckContent(request.Content, request.SubforumId, User.GetUserId());
            }

            try
            {
                _postRepository.Create(post);
            }
            catch (DbUpdateException)
            {
                return BadRequest("Invalid SubforumId, AuthorId or TagId.");
            }
           
            return CreatedAtRoute("GetPost", new { id = post.PostId }, post);
        }

        [HttpGet(Name = "GetAllPosts")]
        [AllowAnonymous]
        public async Task<ActionResult<PageResult<PostDto>>> Get(int page = 1, int pageSize = 10, int? subforumId = null, 
            int? tagId = null, string? search = null)
        {
            var epoch = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            var query = _postRepository.Get()
                .Include(p => p.Images)
                .Where(p => !p.IsDeleted);

            if (subforumId.HasValue)
            {
                query = query.Where(p => p.SubforumId == subforumId.Value);
            }

            if (tagId.HasValue)
            {
                query = query.Where(p => p.TagId == tagId.Value);
            }

            int? currentUserId = User.Identity?.IsAuthenticated == true ? User.GetUserId() : null;

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = $"%{search.Trim()}%";
                query = query.Where(p =>
                    EF.Functions.ILike(p.Title, term) ||
                    EF.Functions.ILike(p.Content, term));
            }

            var total = await query.CountAsync();

            var result = await query
                .OrderByDescending(p =>
                    Math.Log10(Math.Max(Math.Abs(p.Rating), 1)) +
                    ((p.CreationDate - epoch).TotalSeconds / 45000.0) +
                    (Math.Log10(p.Comments.Count(c => !c.IsDeleted) + 1) * 1.2) +
                    (p.IsClosed ? -10 : 0) +
                    (p.IsPinned ? 100000 : 0)
                )
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(p => new PostDto
                {
                    PostId = p.PostId,
                    SubforumId = p.SubforumId,
                    Title = p.Title,
                    Content = p.Content,
                    CreationDate = p.CreationDate,
                    AuthorId = p.AuthorId,
                    Rating = p.Rating,
                    TagId = p.TagId,
                    IsPinned = p.IsPinned,
                    IsClosed = p.IsClosed,
                    Images = p.Images.ToList(),
                    CommentCount = p.Comments.Count(c => !c.IsDeleted),
                    UserVote = currentUserId.HasValue ? p.Votes
                        .Where(v => v.UserId == currentUserId.Value)
                        .Select(v => v.VoteType)
                        .FirstOrDefault() : 0
                })
                .ToListAsync();

            return Ok(new PageResult<PostDto> { Items = result, TotalCount = total });
        }

        [HttpGet("author/{authorId}")]
        [AllowAnonymous]
        public async Task<ActionResult<PageResult<PostDto>>> GetByAuthor(int authorId, int page = 1, int pageSize = 5, 
            int? subforumId = null, int? tagId = null, string? search = null)
        {
            var query = _postRepository.Get()
                .Include(p => p.Images)
                .Where(p => !p.IsDeleted && p.AuthorId == authorId);

            if (subforumId.HasValue)
            {
                query = query.Where(p => p.SubforumId == subforumId.Value);
            }
            if (tagId.HasValue)
            {
                query = query.Where(p => p.TagId == tagId.Value);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = $"%{search.Trim()}%";
                query = query.Where(p =>
                    EF.Functions.ILike(p.Title, term) ||
                    EF.Functions.ILike(p.Content, term));
            }

            int? currentUserId = User.Identity?.IsAuthenticated == true ? User.GetUserId() : null;

            var total = await query.CountAsync();

            var result = await query
                .OrderByDescending(p => p.CreationDate)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(p => new PostDto
                {
                    PostId = p.PostId,
                    SubforumId = p.SubforumId,
                    Title = p.Title,
                    Content = p.Content,
                    CreationDate = p.CreationDate,
                    AuthorId = p.AuthorId,
                    Rating = p.Rating,
                    TagId = p.TagId,
                    IsPinned = p.IsPinned,
                    IsClosed = p.IsClosed,
                    Images = p.Images.ToList(),
                    CommentCount = p.Comments.Count(c => !c.IsDeleted),
                    UserVote = currentUserId.HasValue ? p.Votes
                        .Where(v => v.UserId == currentUserId.Value)
                        .Select(v => v.VoteType)
                        .FirstOrDefault() : 0
                })
                .ToListAsync();

            return Ok(new PageResult<PostDto> { Items = result, TotalCount = total });
        }

        [HttpGet("{id}", Name = "GetPost")]
        [AllowAnonymous]
        public async Task<ActionResult<PostDto>> Get(int Id)
        {
            int? currentUserId = User.Identity?.IsAuthenticated == true ? User.GetUserId() : null;

            var post = await _postRepository.Get()
                .Where(p => p.PostId == Id)
                .Select(p => new PostDto
                {
                    PostId = p.PostId,
                    SubforumId = p.SubforumId,
                    Title = p.Title,
                    Content = p.Content,
                    CreationDate = p.CreationDate,
                    AuthorId = p.AuthorId,
                    Rating = p.Rating,
                    TagId = p.TagId,
                    IsPinned = p.IsPinned,
                    IsClosed = p.IsClosed,
                    ModerationStatus = p.ModerationStatus,
                    Images = p.Images.ToList(),
                    CommentCount = p.Comments.Count(c => !c.IsDeleted),
                    UserVote = currentUserId.HasValue
                        ? p.Votes.Where(v => v.UserId == currentUserId.Value).Select(v => v.VoteType).FirstOrDefault()
                        : 0
                })
                .FirstOrDefaultAsync();

            if (post == null)
            {
                return NotFound();
            }

            return Ok(post);
        }

        [HttpPut("{id}")]
        public IActionResult Update(int Id, [FromBody] Post updatedPost)
        {
            if (updatedPost == null)
            {
                return BadRequest();
            }

            var post = _postRepository.Get()
                .Include(p => p.Images)
                .FirstOrDefault(p => p.PostId == Id);

            if (post == null)
            {
                return NotFound();
            }

            if (_banService.IsBanned(User.GetUserId(), post.SubforumId))
            {
                return StatusCode(403, "You are banned in this subforum.");
            }

            var newTitle = string.IsNullOrWhiteSpace(updatedPost.Title) ? null : updatedPost.Title.Trim();
            if (newTitle == null)
            {
                return BadRequest("Post must contain a title");
            }

            var newContent = string.IsNullOrWhiteSpace(updatedPost.Content) ? null : updatedPost.Content.Trim();
            if (newContent == null)
            {
                return BadRequest("Post must contain a text");
            }

            var currentUserId = User.GetUserId();
            var isAuthor = post.AuthorId == currentUserId;
            var isModerator = User.IsModeratorOf(post.SubforumId);

            if (!isAuthor && !isModerator)
                return Forbid();

            if (updatedPost.Images != null)
            {
                post.Images.Clear();

                foreach (var img in updatedPost.Images)
                {
                    if (!string.IsNullOrWhiteSpace(img.ImageUrl))
                    {
                        post.Images.Add(new PostImage { ImageUrl = img.ImageUrl.Trim() });
                    }
                }
            }
            post.Title = updatedPost.Title.Trim();
            post.Content = newContent;
            post.TagId = updatedPost.TagId;
            post.IsPinned = updatedPost.IsPinned;
            post.IsClosed = updatedPost.IsClosed;

            _postRepository.Update(Id, post);
            return NoContent();
        }

        [HttpDelete("{id}")]
        public IActionResult Delete(int Id)
        {
            var post = _postRepository.Get(Id);
            if (post == null) return NotFound();

            if (_banService.IsBanned(User.GetUserId(), post.SubforumId))
            {
                return StatusCode(403, "You are banned in this subforum.");
            }

            var currentUserId = User.GetUserId();
            if (post.AuthorId != currentUserId && !User.IsModeratorOf(post.SubforumId))
                return Forbid();

            _postRepository.Delete(Id);
            return NoContent();
        }

        public class PostDto
        {
            public int PostId { get; set; }
            public int SubforumId { get; set; }
            public string Title { get; set; } = string.Empty;
            public string Content { get; set; } = string.Empty;
            public DateTime CreationDate { get; set; }
            public int AuthorId { get; set; }
            public int Rating { get; set; }
            public int? TagId { get; set; }
            public bool IsPinned { get; set; }
            public bool IsClosed { get; set; }
            public ModerationStatus ModerationStatus { get; set; }
            public List<PostImage> Images { get; set; } = new();
            public int CommentCount { get; set; }
            public int UserVote { get; set; } // 1 like -1 dislike 0 not voting
        }
    }
}
