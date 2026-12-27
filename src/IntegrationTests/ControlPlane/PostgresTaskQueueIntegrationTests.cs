using System.Collections.Concurrent;
using System.Diagnostics;
using ControlPlane.Data;
using ControlPlane.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shared.Protocol;

namespace IntegrationTests.ControlPlane;

public sealed class PostgresTaskQueueIntegrationTests(PostgresContainerFixture postgres)
    : IClassFixture<PostgresContainerFixture>
{
    [Fact]
    public async Task Migrator_ConcurrentRunsOnFreshDatabase_AppliesMigrationsAndSeedsDefaultProxyOnce()
    {
        var connString = await postgres.CreateDatabaseAsync();
        var factory = new SimpleDbContextFactory(connString);
        var migrator = new ControlPlaneDatabaseMigrator(factory, NullLogger<ControlPlaneDatabaseMigrator>.Instance);

        await Task.WhenAll(
            migrator.MigrateAndSeedAsync(),
            migrator.MigrateAndSeedAsync(),
            migrator.MigrateAndSeedAsync());

        await using var db = await factory.CreateDbContextAsync();
        var pending = await db.Database.GetPendingMigrationsAsync();
        Assert.Empty(pending);

        var defaultProfile = await db.ProxyProfiles.SingleAsync(p => p.Name == ControlPlaneDatabaseMigrator.DefaultProxyProfileName);
        Assert.Equal(ControlPlaneDatabaseMigrator.DefaultSingBoxProxyPort, defaultProfile.ProxyPort);
        Assert.True(defaultProfile.IsEnabled);
    }

    [Fact]
    public async Task Queue_ConcurrentWorkers_NeverClaimSameTaskTwice()
    {
        var connString = await postgres.CreateDatabaseAsync();
        var factory = new SimpleDbContextFactory(connString);
        await new ControlPlaneDatabaseMigrator(factory, NullLogger<ControlPlaneDatabaseMigrator>.Instance).MigrateAndSeedAsync();

        const int taskCount = 10;
        const int workerCount = 14;

        await using (var seedDb = await factory.CreateDbContextAsync())
        {
            for (var i = 0; i < taskCount; i++)
            {
                seedDb.AgentTasks.Add(new AgentTask
                {
                    Id = Guid.NewGuid(),
                    Title = $"Task {i}",
                    Prompt = $"Prompt {i}",
                    Status = AgentTaskStatus.Pending,
                    RepositoryUrl = "https://example.invalid/repo.git",
                    BranchName = $"ershov/task-{i}",
                    PvcName = $"pvc-task-{i}",
                    ProxyProfile = "default",
                    HarnessType = HarnessType.Mock,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(i),
                    UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(i)
                });
            }

            await seedDb.SaveChangesAsync();
        }

        var queue = new PostgresTaskQueueService(factory);
        var claimed = new ConcurrentBag<ClaimedTaskRun>();
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var workers = Enumerable.Range(0, workerCount)
            .Select(async i =>
            {
                await startGate.Task;
                var result = await queue.TryClaimNextTaskAsync($"worker-{i}");
                if (result is not null)
                {
                    claimed.Add(result);
                }
            })
            .ToArray();

        startGate.SetResult();
        await Task.WhenAll(workers);

        Assert.Equal(taskCount, claimed.Count);
        Assert.Equal(taskCount, claimed.Select(c => c.Task.Id).Distinct().Count());
        Assert.Equal(taskCount, claimed.Select(c => c.Run.Id).Distinct().Count());

        await using var verifyDb = await factory.CreateDbContextAsync();
        Assert.Equal(taskCount, await verifyDb.TaskRuns.CountAsync());
        Assert.Equal(0, await verifyDb.AgentTasks.CountAsync(t => t.Status == AgentTaskStatus.Pending));
        Assert.Equal(taskCount, await verifyDb.AgentTasks.CountAsync(t => t.Status == AgentTaskStatus.Running));
    }

    [Fact]
    public async Task Queue_ConcurrentWorkers_NeverStartSecondPodOnOccupiedPvc()
    {
        var connString = await postgres.CreateDatabaseAsync();
        var factory = new SimpleDbContextFactory(connString);
        await new ControlPlaneDatabaseMigrator(factory, NullLogger<ControlPlaneDatabaseMigrator>.Instance).MigrateAndSeedAsync();

        const string sharedPvc = "pvc-shared-workspace";

        await using (var seedDb = await factory.CreateDbContextAsync())
        {
            // 5 Pending tasks contending for the same PVC.
            for (var i = 0; i < 5; i++)
            {
                seedDb.AgentTasks.Add(new AgentTask
                {
                    Id = Guid.NewGuid(),
                    Title = $"Shared PVC Task {i}",
                    Prompt = $"Prompt {i}",
                    Status = AgentTaskStatus.Pending,
                    RepositoryUrl = "https://example.invalid/repo.git",
                    BranchName = "main",
                    PvcName = sharedPvc,
                    ProxyProfile = "default",
                    HarnessType = HarnessType.Mock,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(i),
                    UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(i)
                });
            }

            // 2 independent tasks on their own PVCs that must still be claimable concurrently.
            for (var i = 0; i < 2; i++)
            {
                seedDb.AgentTasks.Add(new AgentTask
                {
                    Id = Guid.NewGuid(),
                    Title = $"Other PVC Task {i}",
                    Prompt = $"Other {i}",
                    Status = AgentTaskStatus.Pending,
                    RepositoryUrl = "https://example.invalid/repo.git",
                    BranchName = "main",
                    PvcName = $"pvc-independent-{i}",
                    ProxyProfile = "default",
                    HarnessType = HarnessType.Mock,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(10 + i),
                    UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(10 + i)
                });
            }

            await seedDb.SaveChangesAsync();
        }

        var queue = new PostgresTaskQueueService(factory);
        var claimed = new ConcurrentBag<ClaimedTaskRun>();
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var workers = Enumerable.Range(0, 10)
            .Select(async i =>
            {
                await startGate.Task;
                var result = await queue.TryClaimNextTaskAsync($"worker-{i}");
                if (result is not null)
                {
                    claimed.Add(result);
                }
            })
            .ToArray();

        startGate.SetResult();
        await Task.WhenAll(workers);

        var sharedClaims = claimed.Where(c => c.Task.PvcName == sharedPvc).ToArray();
        var independentClaims = claimed.Where(c => c.Task.PvcName != sharedPvc).ToArray();

        Assert.Single(sharedClaims);
        Assert.Equal(2, independentClaims.Length);

        // Complete the active run on the shared PVC -> next queued task for that PVC becomes claimable.
        var firstSharedRunId = sharedClaims[0].Run.Id;
        await using (var completeDb = await factory.CreateDbContextAsync())
        {
            var run = await completeDb.TaskRuns.SingleAsync(r => r.Id == firstSharedRunId);
            run.Status = RunStatus.Completed;
            run.Outcome = RunOutcome.Completed;
            run.CompletedAt = DateTimeOffset.UtcNow;
            await completeDb.SaveChangesAsync();
        }

        var nextClaim = await queue.TryClaimNextTaskAsync("worker-followup");
        Assert.NotNull(nextClaim);
        Assert.Equal(sharedPvc, nextClaim!.Task.PvcName);
        Assert.NotEqual(sharedClaims[0].Task.Id, nextClaim.Task.Id);
    }

    [Fact]
    public async Task Queue_RespectsHarnessAccountProfileStatus_NeedsReauthAndCooldown()
    {
        var connString = await postgres.CreateDatabaseAsync();
        var factory = new SimpleDbContextFactory(connString);
        await new ControlPlaneDatabaseMigrator(factory, NullLogger<ControlPlaneDatabaseMigrator>.Instance).MigrateAndSeedAsync();

        var reauthProfileId = Guid.NewGuid();
        var disabledProfileId = Guid.NewGuid();
        var activeCooldownProfileId = Guid.NewGuid();
        var expiredCooldownProfileId = Guid.NewGuid();

        await using (var seedDb = await factory.CreateDbContextAsync())
        {
            seedDb.HarnessAccountProfiles.AddRange(
                new HarnessAccountProfile
                {
                    Id = reauthProfileId,
                    Name = "agy-needs-reauth",
                    HarnessType = HarnessType.Agy,
                    Status = HarnessAccountStatus.NeedsReauth,
                    StatusReason = "401 Unauthorized"
                },
                new HarnessAccountProfile
                {
                    Id = disabledProfileId,
                    Name = "agy-disabled",
                    HarnessType = HarnessType.Agy,
                    Status = HarnessAccountStatus.Disabled,
                    StatusReason = "Disabled by operator"
                },
                new HarnessAccountProfile
                {
                    Id = activeCooldownProfileId,
                    Name = "agy-cooldown-active",
                    HarnessType = HarnessType.Agy,
                    Status = HarnessAccountStatus.Cooldown,
                    CooldownUntil = DateTimeOffset.UtcNow.AddMinutes(30),
                    StatusReason = "429 Too Many Requests"
                },
                new HarnessAccountProfile
                {
                    Id = expiredCooldownProfileId,
                    Name = "agy-cooldown-expired",
                    HarnessType = HarnessType.Agy,
                    Status = HarnessAccountStatus.Cooldown,
                    CooldownUntil = DateTimeOffset.UtcNow.AddMinutes(-5)
                });

            seedDb.AgentTasks.AddRange(
                new AgentTask
                {
                    Id = Guid.NewGuid(),
                    Title = "Blocked by NeedsReauth",
                    Prompt = "p1",
                    RepositoryUrl = "https://example.invalid/repo.git",
                    BranchName = "main",
                    ProxyProfile = "default",
                    HarnessType = HarnessType.Agy,
                    HarnessProfileId = reauthProfileId,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(1)
                },
                new AgentTask
                {
                    Id = Guid.NewGuid(),
                    Title = "Blocked by Disabled",
                    Prompt = "p1b",
                    RepositoryUrl = "https://example.invalid/repo.git",
                    BranchName = "main",
                    ProxyProfile = "default",
                    HarnessType = HarnessType.Agy,
                    HarnessProfileId = disabledProfileId,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(2)
                },
                new AgentTask
                {
                    Id = Guid.NewGuid(),
                    Title = "Blocked by Cooldown",
                    Prompt = "p2",
                    RepositoryUrl = "https://example.invalid/repo.git",
                    BranchName = "main",
                    ProxyProfile = "default",
                    HarnessType = HarnessType.Agy,
                    HarnessProfileId = activeCooldownProfileId,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(3)
                },
                new AgentTask
                {
                    Id = Guid.NewGuid(),
                    Title = "Eligible after Cooldown expired",
                    Prompt = "p3",
                    RepositoryUrl = "https://example.invalid/repo.git",
                    BranchName = "main",
                    ProxyProfile = "default",
                    HarnessType = HarnessType.Agy,
                    HarnessProfileId = expiredCooldownProfileId,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(4)
                });

            await seedDb.SaveChangesAsync();
        }

        var queue = new PostgresTaskQueueService(factory);
        var claimed = await queue.TryClaimNextTaskAsync("worker-1");
        Assert.NotNull(claimed);
        Assert.Equal("Eligible after Cooldown expired", claimed!.Task.Title);

        // Verify expired Cooldown profile was reset to Active atomically on claim.
        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            var profile = await verifyDb.HarnessAccountProfiles.SingleAsync(p => p.Id == expiredCooldownProfileId);
            Assert.Equal(HarnessAccountStatus.Active, profile.Status);
            Assert.Null(profile.CooldownUntil);
        }

        // Remaining three tasks must not be claimed while their profiles are blocked.
        var none = await queue.TryClaimNextTaskAsync("worker-2");
        Assert.Null(none);
    }

    [Fact]
    public async Task Queue_DisabledProxyProfile_IsNotClaimed()
    {
        var connString = await postgres.CreateDatabaseAsync();
        var factory = new SimpleDbContextFactory(connString);
        await new ControlPlaneDatabaseMigrator(factory, NullLogger<ControlPlaneDatabaseMigrator>.Instance).MigrateAndSeedAsync();

        await using (var seedDb = await factory.CreateDbContextAsync())
        {
            seedDb.ProxyProfiles.Add(new ProxyProfileEntity
            {
                Name = "eu-disabled",
                ProxyPort = 10802,
                IsEnabled = false
            });

            seedDb.AgentTasks.Add(new AgentTask
            {
                Id = Guid.NewGuid(),
                Title = "Disabled proxy task",
                Prompt = "p",
                RepositoryUrl = "https://example.invalid/repo.git",
                BranchName = "main",
                ProxyProfile = "eu-disabled",
                HarnessType = HarnessType.Mock
            });

            await seedDb.SaveChangesAsync();
        }

        var queue = new PostgresTaskQueueService(factory);
        Assert.Null(await queue.TryClaimNextTaskAsync("worker-1"));
    }

    [Fact]
    public async Task Queue_ManyTasksOnContendedPvc_DoesNotStarveFreePvc()
    {
        var connString = await postgres.CreateDatabaseAsync();
        var factory = new SimpleDbContextFactory(connString);
        await new ControlPlaneDatabaseMigrator(factory, NullLogger<ControlPlaneDatabaseMigrator>.Instance).MigrateAndSeedAsync();

        const string busyPvc = "pvc-heavy-queue";
        const string freePvc = "pvc-free";

        await using (var seedDb = await factory.CreateDbContextAsync())
        {
            // 20 tasks queued on one PVC + 1 task on a free PVC queued after them.
            for (var i = 0; i < 20; i++)
            {
                seedDb.AgentTasks.Add(new AgentTask
                {
                    Id = Guid.NewGuid(),
                    Title = $"Busy PVC {i}",
                    Prompt = "busy",
                    RepositoryUrl = "https://example.invalid/repo.git",
                    BranchName = "main",
                    PvcName = busyPvc,
                    ProxyProfile = "default",
                    HarnessType = HarnessType.Mock,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(i)
                });
            }

            seedDb.AgentTasks.Add(new AgentTask
            {
                Id = Guid.NewGuid(),
                Title = "Free PVC task",
                Prompt = "free",
                RepositoryUrl = "https://example.invalid/repo.git",
                BranchName = "main",
                PvcName = freePvc,
                ProxyProfile = "default",
                HarnessType = HarnessType.Mock,
                CreatedAt = DateTimeOffset.UtcNow.AddSeconds(100)
            });

            await seedDb.SaveChangesAsync();
        }

        var queue = new PostgresTaskQueueService(factory);
        var first = await queue.TryClaimNextTaskAsync("worker-1");
        var second = await queue.TryClaimNextTaskAsync("worker-2");

        Assert.NotNull(first);
        Assert.Equal(busyPvc, first!.Task.PvcName);

        Assert.NotNull(second);
        Assert.Equal(freePvc, second!.Task.PvcName);
    }

    [Fact]
    public async Task Queue_ConcurrentTasksWithoutPvcName_AllClaimedWithoutDuplicates()
    {
        var connString = await postgres.CreateDatabaseAsync();
        var factory = new SimpleDbContextFactory(connString);
        await new ControlPlaneDatabaseMigrator(factory, NullLogger<ControlPlaneDatabaseMigrator>.Instance).MigrateAndSeedAsync();

        await using (var seedDb = await factory.CreateDbContextAsync())
        {
            for (var i = 0; i < 6; i++)
            {
                seedDb.AgentTasks.Add(new AgentTask
                {
                    Id = Guid.NewGuid(),
                    Title = $"No PVC {i}",
                    Prompt = "p",
                    RepositoryUrl = "https://example.invalid/repo.git",
                    BranchName = "main",
                    PvcName = null,
                    ProxyProfile = "default",
                    HarnessType = HarnessType.Mock,
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(i)
                });
            }

            await seedDb.SaveChangesAsync();
        }

        var queue = new PostgresTaskQueueService(factory);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => queue.TryClaimNextTaskAsync($"w-{i}")));
        var claimed = results.Where(r => r is not null).ToArray();

        Assert.Equal(6, claimed.Length);
        Assert.Equal(6, claimed.Select(c => c!.Task.Id).Distinct().Count());
    }

    private sealed class SimpleDbContextFactory(string connectionString) : IDbContextFactory<ControlPlaneDbContext>
    {
        public ControlPlaneDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
                .UseNpgsql(connectionString, o => o.EnableRetryOnFailure())
                .Options;
            return new ControlPlaneDbContext(options);
        }

        public Task<ControlPlaneDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}

public sealed class PostgresContainerFixture : IAsyncLifetime
{
    private string? _containerId;
    private int _hostPort;

    public async Task InitializeAsync()
    {
        var runOutput = await RunDockerAsync([
            "run", "-d", "--rm",
            "-p", "127.0.0.1:0:5432",
            "-e", "POSTGRES_USER=postgres",
            "-e", "POSTGRES_PASSWORD=postgres",
            "-e", "POSTGRES_DB=postgres",
            "postgres:17.4-alpine"
        ]);

        _containerId = runOutput.Trim();

        try
        {
            var portOutput = await RunDockerAsync(["port", _containerId, "5432/tcp"]);
            // Format: 127.0.0.1:54321
            var firstLine = portOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).First().Trim();
            _hostPort = int.Parse(firstLine[(firstLine.LastIndexOf(':') + 1)..]);

            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            while (DateTimeOffset.UtcNow < deadline)
            {
                try
                {
                    await using var conn = new NpgsqlConnection(BuildConnectionString("postgres"));
                    await conn.OpenAsync();
                    return;
                }
                catch
                {
                    await Task.Delay(250);
                }
            }

            throw new TimeoutException($"Timed out waiting for temporary Postgres container {_containerId} on port {_hostPort}.");
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task<string> CreateDatabaseAsync()
    {
        var dbName = $"test_{Guid.NewGuid():N}";
        await using var adminConn = new NpgsqlConnection(BuildConnectionString("postgres"));
        await adminConn.OpenAsync();

        await using var cmd = adminConn.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE \"{dbName}\"";
        await cmd.ExecuteNonQueryAsync();

        return BuildConnectionString(dbName);
    }

    public async Task DisposeAsync()
    {
        if (!string.IsNullOrWhiteSpace(_containerId))
        {
            try
            {
                await RunDockerAsync(["rm", "-f", _containerId]);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private string BuildConnectionString(string database) =>
        $"Host=127.0.0.1;Port={_hostPort};Database={database};Username=postgres;Password=postgres;Pooling=true;Maximum Pool Size=50";

    private static async Task<string> RunDockerAsync(IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "docker",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start docker CLI.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {string.Join(' ', args)} failed ({process.ExitCode}): {stderr}");
        }

        return stdout;
    }
}
