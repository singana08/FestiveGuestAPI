using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using FestiveGuestAPI.Services;
using FestiveGuestAPI.Models;
using FestiveGuestAPI.DTOs;
using System.Security.Claims;

namespace FestiveGuestAPI.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    [Authorize]
    public class HostPostsController : ControllerBase
    {
        private readonly IHostPostRepository _hostPostRepository;
        private readonly INotificationService _notificationService;

        public HostPostsController(IHostPostRepository hostPostRepository, INotificationService notificationService)
        {
            _hostPostRepository = hostPostRepository;
            _notificationService = notificationService;
        }

        [HttpPost]
        public async Task<IActionResult> CreatePost([FromBody] CreateHostPostRequest request)
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                var userName = User.FindFirst("name")?.Value;
                var userEmail = User.FindFirst(ClaimTypes.Email)?.Value;

                if (string.IsNullOrEmpty(userId))
                {
                    return Unauthorized("User ID not found in token");
                }

                if (string.IsNullOrWhiteSpace(request.Title) || 
                    string.IsNullOrWhiteSpace(request.Content) || 
                    string.IsNullOrWhiteSpace(request.Location))
                {
                    return BadRequest("Title, content, and location are required");
                }

                // The same listing twice (same title and place, still up) only clutters the board.
                var same = (await _hostPostRepository.GetByUserIdAsync(userId)).FirstOrDefault(p =>
                    p.Status == "Active"
                    && string.Equals(p.Title?.Trim(), request.Title.Trim(), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(p.Location?.Trim(), request.Location.Trim(), StringComparison.OrdinalIgnoreCase));
                if (same != null)
                {
                    return Conflict(new { message = $"You already have a listing called “{same.Title}” there. Open My posts to change it instead.", existingId = same.RowKey });
                }

                var post = new HostPostEntity
                {
                    PartitionKey = "HostPost",
                    RowKey = $"post_{DateTime.UtcNow.Ticks}_{Guid.NewGuid().ToString("N")[..8]}",
                    UserId = userId,
                    UserName = userName ?? "Unknown",
                    UserEmail = userEmail ?? "",
                    Title = request.Title.Trim(),
                    Content = request.Content.Trim(),
                    Location = request.Location.Trim(),
                    Amenities = request.Amenities != null ? string.Join(",", request.Amenities) : "",
                    MaxGuests = request.MaxGuests,
                    PricePerNight = request.PricePerNight,
                    CommencementDate = request.CommencementDate,
                    Status = "Active",
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                var createdPost = await _hostPostRepository.CreateAsync(post);

                // Fire-and-forget: notify matching guests
                _ = Task.Run(() => _notificationService.NotifyGuestsAboutHostPostAsync(createdPost));

                return CreatedAtAction(nameof(GetPost), new { id = createdPost.RowKey }, createdPost);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Internal server error", error = ex.Message });
            }
        }

        [HttpGet]
        public async Task<IActionResult> GetAllPosts()
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Unauthorized("User ID not found in token");
                }
                
                var posts = await _hostPostRepository.GetAllActiveAsync();
                var userRepository = HttpContext.RequestServices.GetService<IUserRepository>();
                var currentUser = await userRepository?.GetUserByIdAsync(userId);
                
                if (currentUser?.UserType == "Host")
                {
                    return Ok(new List<object>());
                }
                
                posts = await PostListFilter.PrepareFeedAsync(HttpContext, userId, posts, p => p.UserId, (p, v) => p.UserVerified = v, (p, info) => p.Poster = info, p => p.Location, (p, n) => p.UserName = n);
                return Ok(posts);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Internal server error", error = ex.Message });
            }
        }

        [HttpGet("{id}")]
        public async Task<IActionResult> GetPost(string id)
        {
            try
            {
                var post = await _hostPostRepository.GetByIdAsync(id);
                if (post == null)
                {
                    return NotFound("Post not found");
                }
                return Ok(post);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Internal server error", error = ex.Message });
            }
        }

        [HttpGet("my-posts")]
        public async Task<IActionResult> GetMyPosts()
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Unauthorized("User ID not found in token");
                }

                var allPosts = await _hostPostRepository.GetAllActiveAsync();
                var myPosts = allPosts.Where(p => p.UserId == userId).ToList();
                return Ok(myPosts);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Internal server error", error = ex.Message });
            }
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> DeletePost(string id)
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Unauthorized("User ID not found in token");
                }

                var success = await _hostPostRepository.DeleteAsync(id, userId);
                if (!success)
                {
                    return NotFound("Post not found or unauthorized");
                }

                return NoContent();
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Internal server error", error = ex.Message });
            }
        }

        [HttpPut("{id}")]
        public async Task<IActionResult> UpdatePost(string id, [FromBody] UpdateHostPostRequest request)
        {
            try
            {
                var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrEmpty(userId))
                {
                    return Unauthorized("User ID not found in token");
                }

                var post = await _hostPostRepository.GetByIdAsync(id);
                if (post == null)
                {
                    return NotFound("Post not found");
                }

                if (post.UserId != userId)
                {
                    return Forbid();
                }

                post.Title = request.Title?.Trim() ?? post.Title;
                post.Content = request.Content?.Trim() ?? post.Content;
                post.Location = request.Location?.Trim() ?? post.Location;
                post.Amenities = request.Amenities != null ? string.Join(",", request.Amenities) : post.Amenities;
                post.MaxGuests = request.MaxGuests ?? post.MaxGuests;
                post.PricePerNight = request.PricePerNight ?? post.PricePerNight;
                post.CommencementDate = request.CommencementDate ?? post.CommencementDate;
                post.UpdatedAt = DateTime.UtcNow;

                var updated = await _hostPostRepository.UpdateAsync(post);

                // Fire-and-forget: notify matching guests about update
                _ = Task.Run(() => _notificationService.NotifyGuestsAboutHostPostAsync(updated, isUpdate: true));

                return Ok(updated);
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Internal server error", error = ex.Message });
            }
        }
    }

    public class CreateHostPostRequest
    {
        public string Title { get; set; } = "";
        public string Content { get; set; } = "";
        public string Location { get; set; } = "";
        public List<string>? Amenities { get; set; }
        public int? MaxGuests { get; set; }
        public decimal? PricePerNight { get; set; }
        public DateTime? CommencementDate { get; set; }
    }

    public class UpdateHostPostRequest
    {
        public string? Title { get; set; }
        public string? Content { get; set; }
        public string? Location { get; set; }
        public List<string>? Amenities { get; set; }
        public int? MaxGuests { get; set; }
        public decimal? PricePerNight { get; set; }
        public DateTime? CommencementDate { get; set; }
    }
}