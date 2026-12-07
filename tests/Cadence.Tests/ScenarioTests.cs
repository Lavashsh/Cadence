using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cadence.Contracts.Events;
using Cadence.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cadence.Tests;

public sealed class ScenarioTests : IClassFixture<TestApiFactory>
{
    private readonly HttpClient client;
    private readonly TestApiFactory factory;

    public ScenarioTests(TestApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    [Fact]
    public async Task Board_endpoints_require_authentication()
    {
        var response = await client.GetAsync("/api/boards");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Invalid_password_cannot_authenticate_and_me_requires_a_token()
    {
        var email = $"login-{Guid.NewGuid():N}@example.test";
        const string password = "Cadence-test-789";
        Assert.Equal(HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/auth/register", new { email, password })).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/api/auth/login", new { email, password = "incorrect-password" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task User_can_register_create_board_and_manage_tasks()
    {
        var email = $"test-{Guid.NewGuid():N}@example.test";
        var password = "Cadence-test-123";
        var registered = await client.PostAsJsonAsync("/api/auth/register", new { email, password });
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);

        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        login.EnsureSuccessStatusCode();
        using var loginJson = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var token = loginJson.RootElement.GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        var created = await client.PostAsJsonAsync("/api/boards", new { name = "Acceptance board", description = "Scenario check" });
        created.EnsureSuccessStatusCode();
        using var createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var boardId = createdJson.RootElement.GetProperty("id").GetGuid();

        var boardResponse = await client.GetAsync($"/api/boards/{boardId}");
        boardResponse.EnsureSuccessStatusCode();
        using var board = JsonDocument.Parse(await boardResponse.Content.ReadAsStringAsync());
        var columnId = board.RootElement.GetProperty("columns")[0].GetProperty("id").GetGuid();

        var taskResponse = await client.PostAsJsonAsync($"/api/boards/{boardId}/columns/{columnId}/tasks", new { title = "First task", description = "Check CRUD" });
        taskResponse.EnsureSuccessStatusCode();
        using var taskJson = JsonDocument.Parse(await taskResponse.Content.ReadAsStringAsync());
        var taskId = taskJson.RootElement.GetProperty("id").GetGuid();

        await WaitForPublishedTaskEventAsync(taskId);

        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"/api/boards/{boardId}/tasks/{taskId}", new { title = "Updated task", description = "Edited" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PatchAsJsonAsync($"/api/boards/{boardId}/tasks/{taskId}/move", new { targetColumnId = columnId, position = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/boards/{boardId}/tasks/{taskId}")).StatusCode);
    }

    [Fact]
    public async Task Whitespace_only_board_and_task_names_are_rejected()
    {
        await AuthorizeAsync();
        var invalidBoard = await client.PostAsJsonAsync("/api/boards", new { name = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, invalidBoard.StatusCode);

        var (boardId, columnId) = await CreateBoardAsync();
        var invalidTask = await client.PostAsJsonAsync(
            $"/api/boards/{boardId}/columns/{columnId}/tasks", new { title = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, invalidTask.StatusCode);
    }

    [Fact]
    public async Task A_column_with_tasks_cannot_be_deleted()
    {
        await AuthorizeAsync();
        var (boardId, columnId) = await CreateBoardAsync();
        var createdTask = await client.PostAsJsonAsync(
            $"/api/boards/{boardId}/columns/{columnId}/tasks", new { title = "Keep this task" });
        createdTask.EnsureSuccessStatusCode();

        var response = await client.DeleteAsync($"/api/boards/{boardId}/columns/{columnId}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Owner_can_update_board_invite_remove_member_and_delete_board()
    {
        await AuthorizeAsync();
        var (boardId, _) = await CreateBoardAsync();
        var update = await client.PutAsJsonAsync($"/api/boards/{boardId}", new
        {
            name = "Updated scenario board",
            description = "Board owner actions"
        });
        Assert.Equal(HttpStatusCode.NoContent, update.StatusCode);

        var invitedEmail = $"invite-{Guid.NewGuid():N}@example.test";
        const string invitedPassword = "Cadence-test-456";
        var registration = await client.PostAsJsonAsync("/api/auth/register", new
        {
            email = invitedEmail,
            password = invitedPassword
        });
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);

        var invite = await client.PostAsJsonAsync($"/api/boards/{boardId}/members/invite", new
        {
            email = invitedEmail,
            role = "Viewer"
        });
        Assert.Equal(HttpStatusCode.NoContent, invite.StatusCode);
        var board = await client.GetFromJsonAsync<JsonElement>($"/api/boards/{boardId}");
        Assert.Contains(board.GetProperty("members").EnumerateArray(),
            member => member.GetProperty("email").GetString() == invitedEmail);

        var invitedLogin = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = invitedEmail,
            password = invitedPassword
        });
        invitedLogin.EnsureSuccessStatusCode();
        using var login = JsonDocument.Parse(await invitedLogin.Content.ReadAsStringAsync());
        var invitedUserId = login.RootElement.GetProperty("user").GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"/api/boards/{boardId}/members/{invitedUserId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"/api/boards/{boardId}")).StatusCode);
    }

    [Fact]
    public async Task Owner_can_add_existing_member_and_reject_invalid_roles()
    {
        await AuthorizeAsync();
        var (boardId, _) = await CreateBoardAsync();
        var email = $"member-{Guid.NewGuid():N}@example.test";
        var registration = await client.PostAsJsonAsync("/api/auth/register", new
        {
            email,
            password = "Cadence-test-987"
        });
        Assert.Equal(HttpStatusCode.Created, registration.StatusCode);
        using var registered = JsonDocument.Parse(await registration.Content.ReadAsStringAsync());
        var memberId = registered.RootElement.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PostAsJsonAsync($"/api/boards/{boardId}/members", new
            {
                userId = memberId,
                role = "Viewer"
            })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync($"/api/boards/{boardId}/members", new
            {
                userId = memberId,
                role = "Owner"
            })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync($"/api/boards/{boardId}/members", new
            {
                userId = Guid.NewGuid(),
                role = "Editor"
            })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync($"/api/boards/{boardId}/members", new
            {
                userId = await CurrentUserIdAsync(),
                role = "Viewer"
            })).StatusCode);

        var mine = await client.GetFromJsonAsync<JsonElement>("/api/boards");
        Assert.Contains(mine.EnumerateArray(), board => board.GetProperty("id").GetGuid() == boardId);
    }

    [Fact]
    public async Task Task_assignee_and_target_column_must_belong_to_board()
    {
        await AuthorizeAsync();
        var (boardId, columnId) = await CreateBoardAsync();
        var (otherBoardId, otherColumnId) = await CreateBoardAsync();
        var invalidAssignee = await client.PostAsJsonAsync(
            $"/api/boards/{boardId}/columns/{columnId}/tasks", new
            {
                title = "Unassigned task",
                assigneeId = Guid.NewGuid()
            });
        Assert.Equal(HttpStatusCode.BadRequest, invalidAssignee.StatusCode);

        var created = await client.PostAsJsonAsync(
            $"/api/boards/{boardId}/columns/{columnId}/tasks", new { title = "Movable task" });
        created.EnsureSuccessStatusCode();
        using var task = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var taskId = task.RootElement.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PatchAsJsonAsync($"/api/boards/{boardId}/tasks/{taskId}/move", new
            {
                targetColumnId = otherColumnId,
                position = 0
            })).StatusCode);
        Assert.NotEqual(boardId, otherBoardId);
    }

    [Fact]
    public async Task Owner_can_create_rename_and_delete_empty_columns()
    {
        await AuthorizeAsync();
        var (boardId, _) = await CreateBoardAsync();
        var created = await client.PostAsJsonAsync($"/api/boards/{boardId}/columns", new
        {
            name = "Review",
            position = 3
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var column = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var columnId = column.RootElement.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PutAsJsonAsync($"/api/boards/{boardId}/columns/{columnId}", new
            {
                name = "Code review",
                position = 4
            })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/boards/{boardId}/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.DeleteAsync($"/api/boards/{boardId}/columns/{columnId}")).StatusCode);
    }

    private async Task AuthorizeAsync()
    {
        var email = $"test-{Guid.NewGuid():N}@example.test";
        const string password = "Cadence-test-123";
        Assert.Equal(HttpStatusCode.Created,
            (await client.PostAsJsonAsync("/api/auth/register", new { email, password })).StatusCode);
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        login.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new("Bearer", document.RootElement.GetProperty("accessToken").GetString());
    }

    private async Task<Guid> CurrentUserIdAsync()
    {
        var currentUser = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        return Guid.Parse(currentUser.GetProperty("id").GetString()!);
    }

    private async Task<(Guid BoardId, Guid ColumnId)> CreateBoardAsync()
    {
        var created = await client.PostAsJsonAsync("/api/boards", new { name = "Scenario board" });
        created.EnsureSuccessStatusCode();
        using var createdJson = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var boardId = createdJson.RootElement.GetProperty("id").GetGuid();
        var board = await client.GetFromJsonAsync<JsonElement>($"/api/boards/{boardId}");
        return (boardId, board.GetProperty("columns")[0].GetProperty("id").GetGuid());
    }

    private async Task WaitForPublishedTaskEventAsync(Guid taskId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<CadenceDbContext>();
            var events = await db.OutboxMessages.AsNoTracking()
                .Where(message => message.EventType == nameof(TaskChangedEvent) && message.PublishedAt != null)
                .Select(message => message.Payload)
                .ToListAsync();
            if (events.Any(payload => JsonSerializer.Deserialize<TaskChangedEvent>(payload)?.TaskId == taskId))
                return;
            await Task.Delay(250);
        }

        Assert.Fail($"Task event {taskId} was not published to RabbitMQ before timeout.");
    }
}

public sealed class TestApiFactory : WebApplicationFactory<global::Program>
{
    private readonly Dictionary<string, string?> previousEnvironment = new();

    public TestApiFactory()
    {
        var connection = Environment.GetEnvironmentVariable("TEST_CONNECTION_STRING")
            ?? "Host=localhost;Port=5432;Database=cadence;Username=cadence;Password=change-this-local-password";
        var rabbitHost = Environment.GetEnvironmentVariable("TEST_RABBITMQ_HOST") ?? "amqp://localhost:5672";

        // Program validates these settings before WebApplicationFactory applies ConfigureWebHost.
        SetEnvironment("ConnectionStrings__Default", connection);
        SetEnvironment("Jwt__Key", "test-secret-key-for-cadence-at-least-32-bytes");
        SetEnvironment("Jwt__Issuer", "Cadence");
        SetEnvironment("Jwt__Audience", "Cadence.Client");
        SetEnvironment("RabbitMq__Host", rabbitHost);
        SetEnvironment("RabbitMq__Username", "cadence");
        SetEnvironment("RabbitMq__Password", "cadence-local-password");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var connection = Environment.GetEnvironmentVariable("TEST_CONNECTION_STRING")
            ?? "Host=localhost;Port=5432;Database=cadence;Username=cadence;Password=change-this-local-password";
        var rabbitHost = Environment.GetEnvironmentVariable("TEST_RABBITMQ_HOST") ?? "amqp://localhost:5672";
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = connection,
            ["Jwt:Key"] = "test-secret-key-for-cadence-at-least-32-bytes",
            ["Jwt:Issuer"] = "Cadence",
            ["Jwt:Audience"] = "Cadence.Client",
            ["RabbitMq:Host"] = rabbitHost,
            ["RabbitMq:Username"] = "cadence",
            ["RabbitMq:Password"] = "cadence-local-password"
        }));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;

        foreach (var (key, value) in previousEnvironment)
            Environment.SetEnvironmentVariable(key, value);
    }

    private void SetEnvironment(string key, string value)
    {
        previousEnvironment[key] = Environment.GetEnvironmentVariable(key);
        Environment.SetEnvironmentVariable(key, value);
    }
}
