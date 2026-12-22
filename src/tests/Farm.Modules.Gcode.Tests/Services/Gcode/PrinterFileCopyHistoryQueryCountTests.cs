using System.Data.Common;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Users;
using Farm.Infrastructure.Services.Gcode.PrinterFiles;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.StorageManagement;
using Farm.Infrastructure.Settings;
using Farm.Modules.Gcode.Services.Gcode;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using Xunit.Abstractions;

namespace Farm.Modules.Gcode.Tests.Services.Gcode;

/// <summary>
/// Operation history must authorize its page with a bounded number of queries while showing exactly the rows
/// the per-row live checks would show (issue #4194).
/// </summary>
public sealed class PrinterFileCopyHistoryQueryCountTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ListAsync_BatchedAuthority_MatchesPerRowChecksWithConstantQueryCountAsync()
    {
        await using Fixture test = await Fixture.CreateAsync();
        Dictionary<int, (int Legacy, int Batched)> counts = [];
        foreach (int rows in new[] { 1, 10, 100, 130 })
        {
            Guid actor = await test.SeedActorAsync(rows);
            test.Commands.Enabled = true;
            test.Commands.Count = 0;
            Guid[] expected = await test.LegacyVisibleAsync(actor);
            int legacy = test.Commands.Count;
            test.Commands.Count = 0;
            Guid[] actual = [.. (await test.Service.ListAsync(actor)).Select(x => x.Id)];
            int batched = test.Commands.Count;
            test.Commands.Enabled = false;

            Assert.Equal(expected, actual);
            counts[rows] = (legacy, batched);
            output.WriteLine($"rows={rows} visible={actual.Length} legacyQueries={legacy} batchedQueries={batched}");
            if (rows >= 10)
            {
                Assert.NotEmpty(actual);
                Assert.True(actual.Length < Math.Min(rows, 100), "the fixture must also hide rows");
            }
        }

        // Rows ≥ 10 exercise every authority branch (copy, queue, local View and Submit), so their cost must be identical;
        // a single copy row needs a subset of those queries. 25 = list + permissions + enabled filters + four set filters.
        Assert.Single(counts.Where(x => x.Key >= 10).Select(x => x.Value.Batched).Distinct());
        Assert.All(counts.Values, x => Assert.True(x.Batched <= counts[100].Batched));
        Assert.True(counts[100].Batched <= 25, $"batched history used {counts[100].Batched} queries");
        Assert.True(counts[100].Legacy > 10 * counts[100].Batched);
    }

    [Fact]
    public async Task ListAsync_RoleRevokedBetweenRequests_HidesHistoryWithoutCachingAsync()
    {
        await using Fixture test = await Fixture.CreateAsync();
        Guid actor = await test.SeedActorAsync(20);
        Assert.NotEmpty(await test.Service.ListAsync(actor));

        Role role = await test.Db.Roles.SingleAsync(x => x.Id == test.RoleId);
        role.IsActive = false;
        await test.Db.SaveChangesAsync();
        test.Db.ChangeTracker.Clear();

        Assert.Empty(await test.Service.ListAsync(actor));
        Assert.Empty(await test.LegacyVisibleAsync(actor));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        private Printer[] _sources = [];
        private Dictionary<Guid, Guid> _locations = [];
        private int _sequence;

        public CountingInterceptor Commands { get; } = new();

        public AppDbContext Db { get; private set; } = null!;

        public PrinterFileAccessService Access { get; private set; } = null!;

        public PrinterFileCopyService Service { get; private set; } = null!;

        public Guid RoleId { get; } = Guid.NewGuid();

        public Guid SourceVisible { get; } = Guid.NewGuid();

        public Guid SourceHidden { get; } = Guid.NewGuid();

        public Guid DestinationSubmit { get; } = Guid.NewGuid();

        public Guid DestinationView { get; } = Guid.NewGuid();

        public Guid DestinationDisabled { get; } = Guid.NewGuid();

        public Guid FileSubmit { get; } = Guid.NewGuid();

        public Guid FileView { get; } = Guid.NewGuid();

        public Guid FileHidden { get; } = Guid.NewGuid();

        public static async Task<Fixture> CreateAsync()
        {
            Fixture test = new();
            await test._connection.OpenAsync();
            test.Db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(test._connection).AddInterceptors(test.Commands).Options);
            await test.Db.Database.EnsureCreatedAsync();
            test.Access = new PrinterFileAccessService(
                test.Db, new EfUsersRepository(test.Db), new QueueResourceAuthorizationService(test.Db));
            test.Service = new PrinterFileCopyService(
                test.Db, test.Access, Mock.Of<ISettingsService>(), Mock.Of<IStoragePathService>());
            await test.SeedSharedAsync();
            return test;
        }

        public async Task<Guid> SeedActorAsync(int rows)
        {
            Guid actor = Guid.NewGuid();
            Db.Users.Add(new User { Id = actor, Username = $"history-{actor:N}", Email = $"{actor:N}@history.invalid", IsActive = true });
            Db.UserRoles.Add(new UserRole { Id = Guid.NewGuid(), UserId = actor, RoleId = RoleId, IsActive = true });
            DateTime start = DateTime.UtcNow.AddHours(-1);
            for (int i = 0; i < rows; i++)
            {
                Db.PrinterFileOperations.Add(Variant(actor, i, start.AddSeconds(i)));
                // Another actor's rows are interleaved so the history query's actor filter is exercised.
                Db.PrinterFileOperations.Add(Variant(Guid.NewGuid(), 0, start.AddSeconds(i)));
            }

            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return actor;
        }

        /// <summary>The pre-#4194 per-row loop, used as the visibility oracle and the legacy query-count baseline.</summary>
        public async Task<Guid[]> LegacyVisibleAsync(Guid actor)
        {
            PrinterFileOperation[] recent = await Db.PrinterFileOperations.Include(x => x.Jobs).AsNoTracking()
                .Where(x => x.ActorId == actor && (x.Action == PrinterFileAction.Copy || x.Action == PrinterFileAction.Queue))
                .OrderByDescending(x => x.CreatedAtUtc).Take(100).ToArrayAsync();
            List<Guid> visible = [];
            foreach (PrinterFileOperation operation in recent)
            {
                bool permitted = operation.Action == PrinterFileAction.Queue
                    ? await Access.CanActAsync(actor, operation.SourcePrinterId, operation.Action, operation.DestinationPrinterId)
                    : await Access.CanReadAsync(actor, operation.SourcePrinterId);
                bool local = operation.GcodeFileId is Guid asset
                    ? await Access.CanAccessLocalAsync(actor, asset,
                        operation.Action == PrinterFileAction.Queue ? PrinterGroupAccessLevel.Submit : PrinterGroupAccessLevel.View)
                    : operation.ContentSha256 is null;
                if (permitted && local)
                {
                    visible.Add(operation.Id);
                }
            }

            return [.. visible];
        }

        private PrinterFileOperation Variant(Guid actor, int index, DateTime createdAt)
        {
            (PrinterFileAction action, Guid source, Guid? destination, Guid? file, string? sha) = (index % 11) switch
            {
                0 => (PrinterFileAction.Copy, SourceVisible, (Guid?)null, (Guid?)null, (string?)null),
                1 => (PrinterFileAction.Copy, SourceVisible, null, null, "detached-bytes"),
                2 => (PrinterFileAction.Copy, SourceHidden, null, null, null),
                3 => (PrinterFileAction.Copy, SourceVisible, null, FileView, "bound"),
                4 => (PrinterFileAction.Copy, SourceVisible, null, FileHidden, "bound"),
                5 => (PrinterFileAction.Queue, SourceVisible, DestinationSubmit, FileSubmit, "bound"),
                6 => (PrinterFileAction.Queue, SourceVisible, DestinationView, null, null),
                7 => (PrinterFileAction.Queue, SourceVisible, DestinationDisabled, null, null),
                8 => (PrinterFileAction.Queue, SourceVisible, DestinationSubmit, FileView, "bound"),
                9 => (PrinterFileAction.Queue, SourceVisible, DestinationSubmit, null, null),
                _ => (PrinterFileAction.Queue, SourceHidden, DestinationSubmit, FileSubmit, "bound"),
            };
            int sequence = ++_sequence;
            return new PrinterFileOperation
            {
                Id = Guid.NewGuid(),
                ActorId = actor,
                CommandKeyHash = $"key-{sequence}",
                PayloadSha256 = $"payload-{sequence}",
                SourcePrinterId = source,
                LocationId = _locations[source],
                ObservationRevision = 1,
                ConfigurationGeneration = 1,
                Action = action,
                State = PrinterFileOperationState.LocalReady,
                CommandJson = "{}",
                DestinationPrinterId = destination,
                GcodeFileId = file,
                ContentSha256 = sha,
                CreatedAtUtc = createdAt,
                UpdatedAtUtc = createdAt,
            };
        }

        private async Task SeedSharedAsync()
        {
            Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = "test" };
            PrinterModel model = new() { Id = Guid.NewGuid(), Name = "test", Manufacturer = manufacturer };
            PrinterGroup submitGroup = new() { Id = Guid.NewGuid(), Name = "submit" };
            PrinterGroup viewGroup = new() { Id = Guid.NewGuid(), Name = "view" };
            PrinterGroup hiddenGroup = new() { Id = Guid.NewGuid(), Name = "hidden" };
            Role role = new() { Id = RoleId, Name = "history", IsActive = true };
            Role other = new() { Id = Guid.NewGuid(), Name = "other", IsActive = true };
            Db.AddRange(manufacturer, model, submitGroup, viewGroup, hiddenGroup, role, other);
            Db.AddRange(
                new PrinterGroupAccess { Id = Guid.NewGuid(), PrinterGroupId = submitGroup.Id, RoleId = role.Id, AccessLevel = PrinterGroupAccessLevel.Submit },
                new PrinterGroupAccess { Id = Guid.NewGuid(), PrinterGroupId = viewGroup.Id, RoleId = role.Id, AccessLevel = PrinterGroupAccessLevel.View },
                new PrinterGroupAccess { Id = Guid.NewGuid(), PrinterGroupId = hiddenGroup.Id, RoleId = other.Id, AccessLevel = PrinterGroupAccessLevel.Manage });
            Dictionary<string, Resource> resources = [];
            Dictionary<string, UserAction> actions = [];
            foreach ((string resource, string action) in new[]
                     {
                         ("printer_files", "read"), ("printer_files", "copy"), ("gcode_library", "read"),
                         ("gcode_library", "create"), ("queue", "write"),
                     })
            {
                if (!resources.TryGetValue(resource, out Resource? resourceRow))
                {
                    resourceRow = resources[resource] =
                        new Resource { Id = Guid.NewGuid(), Name = resource, DisplayName = resource, ResourceType = "system" };
                }

                if (!actions.TryGetValue(action, out UserAction? actionRow))
                {
                    actionRow = actions[action] = new UserAction { Id = Guid.NewGuid(), Name = action, DisplayName = action };
                }

                Db.Add(new RolePermission { Id = Guid.NewGuid(), Role = role, Resource = resourceRow, Action = actionRow, Granted = true });
            }

            Printer NewPrinter(Guid id, string name, Guid? group, bool enabled = true) => new()
            {
                Id = id,
                Name = name,
                Manufacturer = manufacturer,
                Model = model,
                ServerUrl = $"http://{name}.invalid",
                BackendPort = 80,
                IsEnabled = enabled,
                PrinterGroupId = group,
                Credential = PrinterCredential.FromApiKey("credential"),
            };
            _sources = [NewPrinter(SourceVisible, "source-visible", viewGroup.Id), NewPrinter(SourceHidden, "source-hidden", hiddenGroup.Id)];
            Db.Printers.AddRange(_sources);
            Db.Printers.AddRange(
                NewPrinter(DestinationSubmit, "destination-submit", submitGroup.Id),
                NewPrinter(DestinationView, "destination-view", viewGroup.Id),
                NewPrinter(DestinationDisabled, "destination-disabled", submitGroup.Id, enabled: false));
            FolderNode folder = new() { Id = Guid.NewGuid(), Path = "/", FolderType = "gcode" };
            Db.Add(folder);
            foreach ((Guid id, Guid group) in new[] { (FileSubmit, submitGroup.Id), (FileView, viewGroup.Id), (FileHidden, hiddenGroup.Id) })
            {
                Db.GcodeFiles.Add(new GcodeFile
                {
                    Id = id,
                    Name = $"{id:N}.gcode",
                    FileName = $"{id:N}.gcode",
                    FilePath = "/",
                    FileHash = id.ToString("N"),
                    FolderId = folder.Id,
                    PrinterGroupId = group,
                });
            }

            foreach (Printer source in _sources)
            {
                Guid location = Guid.NewGuid();
                _locations[source.Id] = location;
                Db.PrinterFileLocations.Add(new()
                {
                    Id = location,
                    RegisteredPrinterId = source.Id,
                    SourcePrinterId = source.Id,
                    StorageRoot = "gcodes",
                    RelativePath = "part.gcode",
                    DisplayName = "part.gcode",
                    IdentityKey = PrinterInventoryPath.ComputeIdentity("gcodes", "part.gcode"),
                    ObservationRevision = 1,
                    ConfigurationGeneration = 1,
                    Availability = PrinterFileAvailability.Available,
                    FirstSeenAtUtc = DateTime.UtcNow,
                    LastSeenAtUtc = DateTime.UtcNow,
                });
            }

            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class CountingInterceptor : DbCommandInterceptor
    {
        public bool Enabled { get; set; }

        public int Count { get; set; }

        private void Record()
        {
            if (Enabled)
            {
                Count++;
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record();
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record();
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Record();
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Record();
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Record();
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Record();
            return ValueTask.FromResult(result);
        }
    }
}
