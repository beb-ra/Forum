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
using System.Data;
using Microsoft.AspNetCore.Authorization;
using ForumWebAPI.Extensions;
using static ForumWebAPI.Controllers.PostsController;
using static ForumWebAPI.Controllers.UsersController;
using System.Drawing.Printing;

namespace ForumWebAPI.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class SubforumsController : ControllerBase
    {
        private readonly ISoftDeleteRepository<Subforum> _subforumRepository;
        private readonly ISoftDeleteRepository<Post> _postRepository;

        public SubforumsController(ISoftDeleteRepository<Subforum> subforumRepository, ISoftDeleteRepository<Post> postRepository)
        {
            _subforumRepository = subforumRepository;
            _postRepository = postRepository;
        }

        [HttpPost]
        public IActionResult Create([FromBody] Subforum subforum)
        {
            if (subforum == null)
            {
                return BadRequest();
            }
            if (!User.IsGlobalAdmin()) return Forbid();

            if (string.IsNullOrEmpty(subforum.Name?.Trim()))
            {
                return BadRequest("Name is required");
            }

            var existingSubforum = _subforumRepository.Get()
                .FirstOrDefault(s => s.Name.ToLower() == subforum.Name.Trim().ToLower());

            if (existingSubforum != null)
            {
                return Conflict("A subforum with this name already exists");
            }

            subforum.Name = subforum.Name.Trim();
            subforum.IsDeleted = false;

            _subforumRepository.Create(subforum);
            return CreatedAtRoute("GetSubforum", new { id = subforum.SubforumId }, subforum);
        }

        [HttpGet(Name = "GetAllSubforums")]
        [AllowAnonymous]
        public ActionResult<IEnumerable<Subforum>> Get()
        {
            var subforums = _subforumRepository.Get().ToList();

            if (User.Identity?.IsAuthenticated == true)
            {
                var claims = User.FindAll("SubforumRole").Select(c => c.Value).ToList();

                var moderatedSubforumIds = claims
                    .Where(r => r.EndsWith(":Moderator"))
                    .Select(r => r.Split(':')[0])
                    .Where(idStr => int.TryParse(idStr, out _))
                    .Select(int.Parse)
                    .ToList();

                if (moderatedSubforumIds.Any())
                {
                    var moderated = subforums.Where(s => moderatedSubforumIds.Contains(s.SubforumId)).ToList();
                    var others = subforums.Where(s => !moderatedSubforumIds.Contains(s.SubforumId)).ToList();

                    return Ok(moderated.Concat(others));
                }
            }
            return Ok(subforums);
        }

        [HttpGet("search", Name = "GetSubforums")]
        public async Task<ActionResult<PageResult<SubforumDto>>> Get(string search = null)
        {
            var query = _subforumRepository.Get()
                .Where(s => !s.IsDeleted);

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = $"%{search.Trim()}%";
                query = query.Where(s =>
                    EF.Functions.ILike(s.Name, term));
            }

            var result = await query
                .Select(u => new SubforumDto
                {
                    SubforumId = u.SubforumId,
                    Name = u.Name,
                    Description = u.Description
                }).ToListAsync();

            return Ok(new PageResult<SubforumDto> { Items = result });
        }

        [HttpGet("{id}", Name = "GetSubforum")]
        [AllowAnonymous]
        public IActionResult Get(int Id)
        {
            Subforum? subforums = _subforumRepository.Get(Id);

            if (subforums == null)
            {
                return NotFound();
            }

            return Ok(subforums);
        }

        public class UpdateSubforumRequest
        {
            public string Name { get; set; } = null!;
            public string? Description { get; set; }
        }


        [HttpPut("{id}")]
        public IActionResult Update(int Id, [FromBody] UpdateSubforumRequest updatedSubforum)
        {
            if (updatedSubforum == null)
            {
                return BadRequest();
            }

            var subforum = _subforumRepository.Get(Id);
            if (subforum == null)
            {
                return NotFound();
            }

            if (!User.IsModeratorOf(Id)) return Forbid();

            if (!string.IsNullOrEmpty(updatedSubforum.Name?.Trim())) { subforum.Name = updatedSubforum.Name.Trim(); }
            subforum.Description = updatedSubforum.Description;

            _subforumRepository.Update(Id, subforum);
            return NoContent();
        }

        [HttpDelete("{id}")]
        public IActionResult Delete(int Id)
        {
            if (!User.IsGlobalAdmin()) return Forbid();

            var deletedSubforum = _subforumRepository.Delete(Id);
            if (deletedSubforum == null)
            {
                return NotFound();
            }

            var subforumPosts = _postRepository.Get()
                .Where(p => p.SubforumId == Id && !p.IsDeleted)
                .ToList();

            foreach (var post in subforumPosts)
            {
                _postRepository.Delete(post.PostId);
            }

            return Ok(deletedSubforum);
        }

        public class SubforumDto
        {
            public int SubforumId { get; set; }
            public string Name { get; set; } = null!;
            public string? Description { get; set; }
        }
    }
}
