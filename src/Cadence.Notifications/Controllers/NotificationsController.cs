using System.Security.Claims;
using Cadence.Notifications.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cadence.Notifications.Controllers;

[ApiController, Authorize]
[Route("api/notifications")]
public sealed class NotificationsController(NotificationDbContext db) : ControllerBase
{
    private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet]
    public async Task<IActionResult> GetMine([FromQuery] int limit = 40, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        var query = db.Notifications.AsNoTracking().Where(x => x.UserId == UserId);
        var unreadCount = await query.CountAsync(x => x.ReadAt == null, ct);
        var items = await query.OrderByDescending(x => x.CreatedAt).Take(limit)
            .Select(x => new { x.Id, x.Title, x.Message, x.TargetUrl, x.CreatedAt, x.ReadAt })
            .ToListAsync(ct);
        return Ok(new { unreadCount, items });
    }

    [HttpPost("{id:guid}/read")]
    public async Task<IActionResult> MarkRead(Guid id, CancellationToken ct)
    {
        var item = await db.Notifications.FirstOrDefaultAsync(x => x.Id == id && x.UserId == UserId, ct);
        if (item is null) return NotFound();
        item.ReadAt ??= DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    [HttpPost("read-all")]
    public async Task<IActionResult> MarkAllRead(CancellationToken ct)
    {
        await db.Notifications.Where(x => x.UserId == UserId && x.ReadAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.ReadAt, DateTimeOffset.UtcNow), ct);
        return NoContent();
    }
}
