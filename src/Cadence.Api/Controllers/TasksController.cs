using System.Security.Claims;
using Cadence.Application.Contracts;
using Cadence.Domain.Entities;
using Cadence.Infrastructure.Persistence;
using Cadence.Api.Hubs;
using Cadence.Api.Messaging;
using Cadence.Contracts.Events;
using Cadence.Api.Metrics;
using Cadence.Infrastructure.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Cadence.Api.Controllers;

[ApiController, Authorize]
[Route("api/boards/{boardId:guid}")]
public sealed class TasksController(CadenceDbContext db, BoardAccessService access, IHubContext<BoardHub> hub, OutboxMessageWriter outbox) : ControllerBase
{
    private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet("tasks")]
    public async Task<IActionResult> GetAll(Guid boardId, CancellationToken ct)
    {
        if (!await access.CanReadAsync(boardId, UserId, ct)) return NotFound();
        var tasks = await db.Tasks.AsNoTracking().Where(x => x.BoardId == boardId)
            .OrderBy(x => x.Column!.Position).ThenBy(x => x.Position)
            .Select(x => new { x.Id, x.ColumnId, x.Title, x.Description, x.AssigneeId, x.DueDate, x.Position, x.CreatedAt, x.UpdatedAt })
            .ToListAsync(ct);
        return Ok(tasks);
    }

    [HttpPost("columns/{columnId:guid}/tasks")]
    public async Task<IActionResult> Create(Guid boardId, Guid columnId, CreateTaskRequest request, CancellationToken ct)
    {
        if (!await access.CanEditAsync(boardId, UserId, ct)) return Forbid();
        var column = await db.Columns.FirstOrDefaultAsync(x => x.Id == columnId && x.BoardId == boardId, ct);
        if (column is null) return NotFound();
        if (request.AssigneeId.HasValue &&
            !await db.BoardMembers.AnyAsync(x => x.BoardId == boardId && x.UserId == request.AssigneeId, ct))
            return BadRequest(new { message = "Assignee must be a member of this board." });

        var max = await db.Tasks.Where(x => x.ColumnId == columnId)
            .Select(x => (int?)x.Position).MaxAsync(ct) ?? -1;
        var task = new TaskItem
        {
            BoardId = boardId, ColumnId = columnId, Title = request.Title.Trim(),
            Description = request.Description, AssigneeId = request.AssigneeId,
            DueDate = request.DueDate, Position = request.Position ?? max + 1
        };
        db.Tasks.Add(task);
        outbox.Enqueue(new TaskChangedEvent(Guid.NewGuid(), task.Id, boardId, task.Title, task.AssigneeId, UserId, outbox.CorrelationId, "Created", DateTimeOffset.UtcNow));
        await db.SaveChangesAsync(ct);
        ApiMetrics.TasksCreated.Inc();
        await hub.Clients.Group(boardId.ToString()).SendAsync("TaskCreated", task.Id, ct);
        return Created($"/api/boards/{boardId}/tasks/{task.Id}", new
        {
            task.Id, task.ColumnId, task.Title, task.Description, task.AssigneeId,
            task.DueDate, task.Position, task.CreatedAt, task.UpdatedAt
        });
    }

    [HttpPut("tasks/{taskId:guid}")]
    public async Task<IActionResult> Update(Guid boardId, Guid taskId, UpdateTaskRequest request, CancellationToken ct)
    {
        if (!await access.CanEditAsync(boardId, UserId, ct)) return Forbid();
        var task = await db.Tasks.FirstOrDefaultAsync(x => x.Id == taskId && x.BoardId == boardId, ct);
        if (task is null) return NotFound();
        if (request.AssigneeId.HasValue &&
            !await db.BoardMembers.AnyAsync(x => x.BoardId == boardId && x.UserId == request.AssigneeId, ct))
            return BadRequest(new { message = "Assignee must be a member of this board." });
        task.Title = request.Title.Trim();
        task.Description = request.Description;
        task.AssigneeId = request.AssigneeId;
        task.DueDate = request.DueDate;
        task.UpdatedAt = DateTimeOffset.UtcNow;
        outbox.Enqueue(new TaskChangedEvent(Guid.NewGuid(), task.Id, boardId, task.Title, task.AssigneeId, UserId, outbox.CorrelationId, "Updated", task.UpdatedAt));
        await db.SaveChangesAsync(ct);
        ApiMetrics.TasksUpdated.Inc();
        await hub.Clients.Group(boardId.ToString()).SendAsync("TaskUpdated", taskId, ct);
        return NoContent();
    }

    [HttpPatch("tasks/{taskId:guid}/move")]
    public async Task<IActionResult> Move(Guid boardId, Guid taskId, MoveTaskRequest request, CancellationToken ct)
    {
        if (!await access.CanEditAsync(boardId, UserId, ct)) return Forbid();
        var task = await db.Tasks.FirstOrDefaultAsync(x => x.Id == taskId && x.BoardId == boardId, ct);
        if (task is null) return NotFound();
        var target = await db.Columns.FirstOrDefaultAsync(x => x.Id == request.TargetColumnId && x.BoardId == boardId, ct);
        if (target is null) return BadRequest(new { message = "Target column does not belong to this board." });

        var sourceColumnId = task.ColumnId;
        var sourceTasks = await db.Tasks
            .Where(x => x.ColumnId == sourceColumnId && x.Id != taskId)
            .OrderBy(x => x.Position).ToListAsync(ct);
        var targetTasks = sourceColumnId == target.Id
            ? sourceTasks
            : await db.Tasks.Where(x => x.ColumnId == target.Id)
                .OrderBy(x => x.Position).ToListAsync(ct);
        var insertionIndex = Math.Clamp(request.Position, 0, targetTasks.Count);
        targetTasks.Insert(insertionIndex, task);
        if (sourceColumnId != target.Id)
        {
            for (var index = 0; index < sourceTasks.Count; index++) sourceTasks[index].Position = index;
        }
        for (var index = 0; index < targetTasks.Count; index++)
        {
            targetTasks[index].ColumnId = target.Id;
            targetTasks[index].Position = index;
        }
        task.UpdatedAt = DateTimeOffset.UtcNow;
        outbox.Enqueue(new TaskChangedEvent(Guid.NewGuid(), task.Id, boardId, task.Title, task.AssigneeId, UserId, outbox.CorrelationId, "Moved", task.UpdatedAt));
        await db.SaveChangesAsync(ct);
        ApiMetrics.TasksMoved.Inc();
        await hub.Clients.Group(boardId.ToString()).SendAsync("TaskMoved", taskId, ct);
        return NoContent();
    }

    [HttpDelete("tasks/{taskId:guid}")]
    public async Task<IActionResult> Delete(Guid boardId, Guid taskId, CancellationToken ct)
    {
        if (!await access.CanEditAsync(boardId, UserId, ct)) return Forbid();
        var task = await db.Tasks.FirstOrDefaultAsync(x => x.Id == taskId && x.BoardId == boardId, ct);
        if (task is null) return NotFound();
        outbox.Enqueue(new TaskChangedEvent(Guid.NewGuid(), task.Id, boardId, task.Title, task.AssigneeId, UserId, outbox.CorrelationId, "Deleted", DateTimeOffset.UtcNow));
        db.Tasks.Remove(task);
        await db.SaveChangesAsync(ct);
        ApiMetrics.TasksDeleted.Inc();
        await hub.Clients.Group(boardId.ToString()).SendAsync("TaskDeleted", taskId, ct);
        return NoContent();
    }
}
