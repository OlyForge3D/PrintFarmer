using System.Security.Claims;
using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services;
using Farm.Modules.Administration.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Farm.Modules.Administration.Tests.Controllers;

/// <summary>Account-level page-tour claim contract (issue #4016).</summary>
public sealed class SettingsControllerPageTourClaimTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly DbContextOptions<AppDbContext> _options;

    public SettingsControllerPageTourClaimTests()
    {
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();
    }

    [Fact]
    public async Task Claim_FirstVisitClaimsOnce_LaterVisitsFromAnyContextDoNot()
    {
        Guid userId = await CreateUserAsync();

        Assert.True((await ClaimAsync(userId, "printers")).Claimed);
        // A separate DbContext models a second browser/device for the same account.
        Assert.False((await ClaimAsync(userId, "printers")).Claimed);
        Assert.False((await ClaimAsync(userId, "printers")).Claimed);

        using var db = new AppDbContext(_options);
        UserPageTourView row = await db.UserPageTourViews.SingleAsync();
        Assert.Equal((userId, "printers"), (row.UserId, row.TourId));
    }

    [Fact]
    public async Task Claim_IsIndependentPerTourAndPerAccount()
    {
        Guid first = await CreateUserAsync();
        Guid second = await CreateUserAsync();

        Assert.True((await ClaimAsync(first, "dashboard")).Claimed);
        Assert.True((await ClaimAsync(first, "settings")).Claimed);
        Assert.True((await ClaimAsync(second, "dashboard")).Claimed);
        Assert.False((await ClaimAsync(second, "dashboard")).Claimed);
    }

    [Fact]
    public async Task Claim_ConcurrentWinnerInsertedAfterCheck_ReturnsNotClaimed()
    {
        Guid userId = await CreateUserAsync();
        // Another device inserts the row between this request's existence check and its save.
        var racer = new RacingInsertInterceptor(_options, userId, "print-queue");
        DbContextOptions<AppDbContext> racingOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection).AddInterceptors(racer).Options;

        using (var db = new AppDbContext(racingOptions))
        {
            IActionResult result = await CreateController(db, userId).ClaimPageTourAsync("print-queue", CancellationToken.None);
            Assert.False(Response(result).Claimed);
        }

        Assert.True(racer.Fired);
        using var verify = new AppDbContext(_options);
        Assert.Equal(1, await verify.UserPageTourViews.CountAsync());
    }

    [Fact]
    public async Task Claim_NonUniqueSaveFailure_Propagates()
    {
        // No user row: the foreign key fails and no winning claim exists, so the error is not masked.
        using var db = new AppDbContext(_options);
        await Assert.ThrowsAsync<DbUpdateException>(
            () => CreateController(db, Guid.NewGuid()).ClaimPageTourAsync("printers", CancellationToken.None));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("Printers")]
    [InlineData("")]
    [InlineData("printers ")]
    public async Task Claim_UnknownTour_Returns400WithoutPersisting(string tourId)
    {
        Guid userId = await CreateUserAsync();
        using (var db = new AppDbContext(_options))
        {
            Assert.IsType<BadRequestObjectResult>(
                await CreateController(db, userId).ClaimPageTourAsync(tourId, CancellationToken.None));
        }

        using var verify = new AppDbContext(_options);
        Assert.Empty(await verify.UserPageTourViews.ToListAsync());
    }

    [Fact]
    public async Task Claim_DeletingUser_CascadesTourRecords()
    {
        Guid userId = await CreateUserAsync();
        _ = await ClaimAsync(userId, "settings");

        using (var db = new AppDbContext(_options))
        {
            db.Users.Remove(await db.Users.SingleAsync(u => u.Id == userId));
            await db.SaveChangesAsync();
        }

        using var verify = new AppDbContext(_options);
        Assert.Empty(await verify.UserPageTourViews.ToListAsync());
    }

    [Fact]
    public async Task Serialize_Response_UsesCamelCase()
    {
        Guid userId = await CreateUserAsync();
        PageTourClaimResponse response = await ClaimAsync(userId, "dashboard");
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Equal("dashboard", json.RootElement.GetProperty("tourId").GetString());
        Assert.True(json.RootElement.GetProperty("claimed").GetBoolean());
    }

    public void Dispose() => _connection.Dispose();

    private async Task<Guid> CreateUserAsync()
    {
        Guid userId = Guid.NewGuid();
        using var db = new AppDbContext(_options);
        db.Users.Add(new User { Id = userId, Username = userId.ToString(), Email = $"{userId}@test.com", PasswordHash = "x" });
        await db.SaveChangesAsync();
        return userId;
    }

    private async Task<PageTourClaimResponse> ClaimAsync(Guid userId, string tourId)
    {
        using var db = new AppDbContext(_options);
        return Response(await CreateController(db, userId).ClaimPageTourAsync(tourId, CancellationToken.None));
    }

    private static SettingsController CreateController(AppDbContext db, Guid userId) =>
        new(Mock.Of<IFarmSettingsService>(), db, NullLogger<SettingsController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString())], "test"))
                }
            }
        };

    private static PageTourClaimResponse Response(IActionResult result) =>
        Assert.IsType<PageTourClaimResponse>(Assert.IsType<OkObjectResult>(result).Value);

    private sealed class RacingInsertInterceptor(DbContextOptions<AppDbContext> options, Guid userId, string tourId)
        : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired)
            {
                Fired = true;
                using var other = new AppDbContext(options);
                other.UserPageTourViews.Add(new UserPageTourView { UserId = userId, TourId = tourId });
                await other.SaveChangesAsync(cancellationToken);
            }

            return result;
        }
    }
}
