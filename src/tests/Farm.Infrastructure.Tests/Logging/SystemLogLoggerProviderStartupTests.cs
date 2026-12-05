using Farm.Infrastructure.Data;
using Farm.Infrastructure.Logging;
using Farm.Infrastructure.Services.Startup;
using Farm.Infrastructure.Settings;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace Farm.Infrastructure.Tests.Logging;

/// <summary>
/// Regression coverage for issue #1567's pre-schema database logging.
/// </summary>
public sealed class SystemLogLoggerProviderStartupTests
{
    [Fact]
    public async Task LogWarning_UsesCorrelationHeadersThenMiddlewareAndTraceFallbacks()
    {
        var startupStatus = new Mock<IStartupStatus>();
        _ = startupStatus.SetupGet(status => status.IsDatabaseSchemaReady).Returns(true);
        _ = startupStatus.SetupGet(status => status.IsFailed).Returns(false);
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"system-log-correlation-{Guid.NewGuid()}")
            .Options;

        var services = new ServiceCollection();
        _ = services.AddHttpContextAccessor();
        _ = services.AddScoped(_ => new AppDbContext(dbOptions));

        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        using var provider = new SystemLogLoggerProvider(serviceProvider, startupStatus.Object, LogLevel.Warning);
        ILogger logger = provider.CreateLogger("Correlation");
        IHttpContextAccessor accessor = serviceProvider.GetRequiredService<IHttpContextAccessor>();

        DefaultHttpContext context = new();
        accessor.HttpContext = context;
        context.TraceIdentifier = "trace-id";
        context.Request.Headers["X-Correlation-Id"] = new[] { "correlation-first", "correlation-second" };
        context.Request.Headers["X-Request-Id"] = new[] { "request-first", "request-second" };
        context.Items["CorrelationId"] = "middleware-id";
        logger.LogWarning("Correlation header takes precedence over middleware item");

        context.Items.Remove("CorrelationId");
        logger.LogWarning("First correlation header value");

        context.Request.Headers["X-Correlation-Id"] = new[] { "   ", "ignored-correlation-second" };
        context.Items["CorrelationId"] = "middleware-id";
        logger.LogWarning("Blank correlation header falls back to request header");

        context.Request.Headers.Remove("X-Correlation-Id");
        logger.LogWarning("Request header takes precedence over middleware item");

        context.Request.Headers["X-Request-Id"] = new[] { "   ", "ignored-request-second" };
        logger.LogWarning("Blank headers fall back to middleware item");

        context.Request.Headers.Remove("X-Request-Id");
        logger.LogWarning("Middleware correlation fallback");

        context.Items.Clear();
        logger.LogWarning("Trace identifier fallback");

        await using var assertionContext = new AppDbContext(dbOptions);
        Dictionary<string, string?> persisted = [];
        DateTime persistenceDeadline = DateTime.UtcNow.AddSeconds(10);
        while (persisted.Count < 7 && DateTime.UtcNow < persistenceDeadline)
        {
            persisted = await assertionContext.SystemLogs
                .Where(log => log.Source == "Correlation")
                .ToDictionaryAsync(log => log.Message, log => log.CorrelationId);
            if (persisted.Count < 7)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25));
            }
        }

        persisted.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["Correlation header takes precedence over middleware item"] = "correlation-first",
            ["First correlation header value"] = "correlation-first",
            ["Blank correlation header falls back to request header"] = "request-first",
            ["Request header takes precedence over middleware item"] = "request-first",
            ["Blank headers fall back to middleware item"] = "middleware-id",
            ["Middleware correlation fallback"] = "middleware-id",
            ["Trace identifier fallback"] = "trace-id",
        });
    }

    [Fact]
    public async Task LogWarning_WithoutHttpContext_UsesInnermostScopedCorrelationId()
    {
        var startupStatus = new Mock<IStartupStatus>();
        _ = startupStatus.SetupGet(status => status.IsDatabaseSchemaReady).Returns(true);
        _ = startupStatus.SetupGet(status => status.IsFailed).Returns(false);
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"system-log-scope-correlation-{Guid.NewGuid()}")
            .Options;

        var services = new ServiceCollection();
        _ = services.AddHttpContextAccessor();
        _ = services.AddScoped(_ => new AppDbContext(dbOptions));

        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        using var provider = new SystemLogLoggerProvider(serviceProvider, startupStatus.Object, LogLevel.Warning);
        ILogger logger = provider.CreateLogger("ScopedCorrelation");
        ILogger otherLogger = provider.CreateLogger("ScopedCorrelation");
        IHttpContextAccessor accessor = serviceProvider.GetRequiredService<IHttpContextAccessor>();

        using (logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = "outer-id" }))
        {
            otherLogger.LogWarning("Scope from another logger of the same provider");
            using (logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = "   " }))
            {
                logger.LogWarning("Blank inner scope keeps outer correlation");
            }

            using (logger.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = "inner-id" }))
            {
                logger.LogWarning("Innermost scope wins");

                DefaultHttpContext context = new();
                context.Request.Headers["X-Correlation-Id"] = "header-id";
                accessor.HttpContext = context;
                logger.LogWarning("Live HTTP context takes precedence over scope");
                accessor.HttpContext = null;
            }

            logger.LogWarning("Disposed inner scope restores outer correlation");
            await Task.Run(() => logger.LogWarning("Scope flows into detached work"));
        }

        logger.LogWarning("No scope and no HTTP context");

        await using var assertionContext = new AppDbContext(dbOptions);
        Dictionary<string, string?> persisted = [];
        DateTime persistenceDeadline = DateTime.UtcNow.AddSeconds(10);
        while (persisted.Count < 7 && DateTime.UtcNow < persistenceDeadline)
        {
            persisted = await assertionContext.SystemLogs
                .Where(log => log.Source == "ScopedCorrelation")
                .ToDictionaryAsync(log => log.Message, log => log.CorrelationId);
            if (persisted.Count < 7)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25));
            }
        }

        persisted.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["Scope from another logger of the same provider"] = "outer-id",
            ["Blank inner scope keeps outer correlation"] = "outer-id",
            ["Innermost scope wins"] = "inner-id",
            ["Live HTTP context takes precedence over scope"] = "header-id",
            ["Disposed inner scope restores outer correlation"] = "outer-id",
            ["Scope flows into detached work"] = "outer-id",
            ["No scope and no HTTP context"] = null,
        });
    }

    [Fact]
    public async Task LogWarning_BeforeDatabaseSchemaReady_DoesNotResolveDatabaseServices()
    {
        bool databaseSchemaReady = false;
        var schemaCheckObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startupStatus = new Mock<IStartupStatus>();
        _ = startupStatus
            .SetupGet(status => status.IsDatabaseSchemaReady)
            .Returns(() =>
            {
                _ = schemaCheckObserved.TrySetResult();
                return Volatile.Read(ref databaseSchemaReady);
            });
        _ = startupStatus.SetupGet(status => status.IsFailed).Returns(false);
        int settingsResolutionCount = 0;
        int dbResolutionCount = 0;
        var dbResolved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settingsService = new Mock<ISettingsService>();
        _ = settingsService
            .Setup(service => service.Get<SystemLogSettings>())
            .Returns(new SystemLogSettings());

        var services = new ServiceCollection();
        _ = services.AddHttpContextAccessor();
        _ = services.AddScoped<ISettingsService>(_ =>
        {
            settingsResolutionCount++;
            return settingsService.Object;
        });
        DbContextOptions<AppDbContext> dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"system-log-startup-{Guid.NewGuid()}")
            .Options;
        _ = services.AddScoped(_serviceProvider =>
        {
            _ = Interlocked.Increment(ref dbResolutionCount);
            _ = dbResolved.TrySetResult();
            return new AppDbContext(dbOptions);
        });

        using ServiceProvider serviceProvider = services.BuildServiceProvider();
        using var provider = new SystemLogLoggerProvider(
            serviceProvider,
            startupStatus.Object,
            LogLevel.Warning);
        ILogger logger = provider.CreateLogger("Startup");

        // Timeouts below are generous (10s, vs. a 3s baseline) because this suite now runs
        // with full processor-count parallelism: dozens of test hosts can be alive and
        // scheduling background work concurrently, so a background flush task here may
        // legitimately wait longer for CPU time than it would in isolation.
        await schemaCheckObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));

        for (int index = 0; index < 50; index++)
        {
            logger.LogWarning("Warning {Index} emitted before schema initialization", index);
        }

        settingsResolutionCount.Should().Be(
            0,
            "database-backed settings must not be resolved before migrations complete and the host starts");
        Volatile.Read(ref dbResolutionCount).Should().Be(
            0,
            "queued log writes must not resolve AppDbContext before migrations complete");

        Volatile.Write(ref databaseSchemaReady, true);
        logger.LogWarning("Warning emitted after schema initialization");

        settingsResolutionCount.Should().Be(1);
        Task completed = await Task.WhenAny(dbResolved.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        completed.Should().Be(
            dbResolved.Task,
            "queued database log writes should resume once the schema-ready signal is set");

        await using var assertionContext = new AppDbContext(dbOptions);
        List<string> persistedPreSchemaLogs = [];
        DateTime persistenceDeadline = DateTime.UtcNow.AddSeconds(10);
        while (persistedPreSchemaLogs.Count < 50 && DateTime.UtcNow < persistenceDeadline)
        {
            persistedPreSchemaLogs = await assertionContext.SystemLogs
                .Where(log => log.Message.StartsWith("Warning ") && log.Message.Contains("before schema initialization"))
                .Select(log => log.Message)
                .ToListAsync();
            if (persistedPreSchemaLogs.Count < 50)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25));
            }
        }

        string[] expectedPreSchemaLogs = Enumerable.Range(0, 50)
            .Select(index => $"Warning {index} emitted before schema initialization")
            .ToArray();
        persistedPreSchemaLogs.Should().BeEquivalentTo(
            expectedPreSchemaLogs,
            "all logs queued before schema readiness should be persisted after the gate opens");
    }
}
