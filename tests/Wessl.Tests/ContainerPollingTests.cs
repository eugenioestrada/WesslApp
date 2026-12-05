using Wessl.App.Services;
using Wessl.Domain;

namespace Wessl.Tests;

public sealed class ContainerPollingTests
{
    [Fact]
    public async Task PollsOnlyDuringVisibleSessionsOrManualRefresh()
    {
        var client = new RecordingClient();
        var polling = new ContainerPolling(new ContainerService(client, action => action(), new UnusedShellLauncher()));

        polling.Tick();
        Assert.Equal(0, client.Calls);

        polling.Start();
        polling.Start();
        polling.Tick();
        Assert.Equal(2, client.Calls);

        polling.Stop();
        polling.Tick();
        Assert.Equal(2, client.Calls);

        await polling.RefreshAsync();
        Assert.Equal(3, client.Calls);

        polling.Start();
        Assert.Equal(4, client.Calls);
        polling.Stop();
    }

    [Fact]
    public async Task StopCancelsInFlightRefreshAndSuppressesLateResult()
    {
        var client = new BlockingClient();
        var update = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new ContainerService(client, action => update.SetResult(action), new UnusedShellLauncher());
        var polling = new ContainerPolling(service);

        polling.Start();
        polling.Tick();
        Assert.Equal(1, client.Calls);
        polling.Stop();
        Assert.True(client.Token.IsCancellationRequested);

        client.Complete();
        var apply = await update.Task.WaitAsync(TimeSpan.FromSeconds(5));
        apply();

        Assert.Empty(service.Containers);
        Assert.Null(service.Error);
    }

    [Fact]
    public async Task StopSuppressesAlreadyDispatchedResult()
    {
        var updates = new List<Action>();
        var service = new ContainerService(new RecordingClient(), updates.Add, new UnusedShellLauncher());
        var polling = new ContainerPolling(service);

        Assert.False(service.HasRefreshed);
        polling.Start();
        Assert.Equal(2, updates.Count);
        polling.Stop();
        updates[0]();
        updates[1]();

        Assert.Empty(service.Containers);
        Assert.False(service.HasRefreshed);
        Assert.False(service.IsRefreshing);
        await polling.RefreshAsync();
        updates[2]();
        updates[3]();
        Assert.Single(service.Containers);
        Assert.True(service.HasRefreshed);
    }

    [Fact]
    public async Task ReopeningWaitsForCancelledRefreshThenStartsANewOne()
    {
        var client = new ReopeningClient();
        var polling = new ContainerPolling(new ContainerService(client, action => action(), new UnusedShellLauncher()));

        polling.Start();
        polling.Stop();
        polling.Start();
        Assert.Equal(1, client.Calls);

        client.CompleteFirst();
        await client.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, client.Calls);
        polling.Stop();
    }

    [Fact]
    public async Task RefreshAppliesInspectDiagnosticsAndReportsInspectionFailureSeparately()
    {
        var client = new RecordingClient
        {
            Diagnostics = new Dictionary<string, ContainerDiagnostics>(StringComparer.Ordinal)
            {
                ["id"] = new(ContainerHealthStatus.Healthy, 0, null, null)
            }
        };
        var service = new ContainerService(client, action => action(), new UnusedShellLauncher());

        await service.RefreshAsync();

        Assert.Equal(ContainerHealthStatus.Healthy, Assert.Single(service.Containers).Diagnostics.Health);
        Assert.Null(service.DiagnosticsError);

        client.DiagnosticsError = new InvalidOperationException("inspect is unsupported");
        await service.RefreshAsync();

        Assert.Equal(ContainerDiagnostics.Unavailable, Assert.Single(service.Containers).Diagnostics);
        Assert.Equal("ContainerDiagnosticsLoadError", service.DiagnosticsError?.ResourceKey);
    }

    [Fact]
    public async Task InitialListIsVisibleBeforeDiagnosticsComplete()
    {
        var pending = new TaskCompletionSource<IReadOnlyDictionary<string, ContainerDiagnostics>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingClient { PendingDiagnostics = pending.Task };
        var service = new ContainerService(client, action => action(), new UnusedShellLauncher());

        var refresh = service.RefreshAsync();

        Assert.False(refresh.IsCompleted);
        Assert.True(service.HasRefreshed);
        Assert.True(service.IsLoadingInitialDiagnostics);
        Assert.Equal("id", Assert.Single(service.Containers).Id);
        Assert.Null(service.DiagnosticsError);

        pending.SetResult(new Dictionary<string, ContainerDiagnostics>
        {
            ["id"] = new(ContainerHealthStatus.Healthy, 0, null, null)
        });
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(service.IsLoadingInitialDiagnostics);
        Assert.False(service.IsRefreshing);
        Assert.Equal(ContainerHealthStatus.Healthy, Assert.Single(service.Containers).Diagnostics.Health);
    }

    [Fact]
    public async Task CancelledRefreshDoesNotApplyAnInitiallyQueuedListOrLateDiagnostics()
    {
        var pending = new TaskCompletionSource<IReadOnlyDictionary<string, ContainerDiagnostics>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new RecordingClient { PendingDiagnostics = pending.Task };
        var updates = new List<Action>();
        var service = new ContainerService(client, updates.Add, new UnusedShellLauncher());
        using var session = new CancellationTokenSource();

        var refresh = service.RefreshAsync(session.Token);
        Assert.Equal(2, updates.Count);

        session.Cancel();
        pending.SetResult(new Dictionary<string, ContainerDiagnostics>
        {
            ["id"] = new(ContainerHealthStatus.Healthy, 0, null, null)
        });
        await refresh.WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var update in updates)
        {
            update();
        }

        Assert.Empty(service.Containers);
        Assert.False(service.HasRefreshed);
        Assert.False(service.IsLoadingInitialDiagnostics);
        Assert.False(service.IsRefreshing);
    }

    [Fact]
    public async Task ManualRetryQueuesBehindACancellingLoadAndCoalescesRepeatedClicks()
    {
        var client = new ReopeningClient();
        var service = new ContainerService(client, action => action(), new UnusedShellLauncher());
        var polling = new ContainerPolling(service);
        polling.Start();
        polling.Stop();

        var retry = polling.RefreshAsync();
        Assert.Same(retry, polling.RefreshAsync());
        Assert.False(retry.IsCompleted);
        Assert.Equal(1, client.Calls);

        client.CompleteFirst();
        await retry.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, client.Calls);
        Assert.True(service.HasRefreshed);
    }

    [Fact]
    public async Task TimedOutInitialQueryReportsTimeoutAndAllowsRetry()
    {
        var client = new RecordingClient { ListError = new TimeoutException() };
        var service = new ContainerService(client, action => action(), new UnusedShellLauncher());
        var polling = new ContainerPolling(service);

        await polling.RefreshAsync();
        Assert.False(service.HasRefreshed);
        Assert.False(service.IsRefreshing);
        Assert.Equal("ContainerQueryTimeout",
            Assert.IsType<LocalizedMessage>(Assert.Single(service.RefreshError!.Arguments)).ResourceKey);

        client.ListError = null;
        await polling.RefreshAsync();
        Assert.True(service.HasRefreshed);
        Assert.Single(service.Containers);
        Assert.Null(service.RefreshError);
    }

    [Fact]
    public async Task InitialRefreshFailureDoesNotReportAnEmptyListAsLoaded()
    {
        var client = new RecordingClient
        {
            ListError = new InvalidOperationException("temporary failure")
        };
        var service = new ContainerService(client, action => action(), new UnusedShellLauncher());

        await service.RefreshAsync();

        Assert.False(service.HasRefreshed);
        Assert.False(service.IsRefreshing);
        Assert.Empty(service.Containers);
        Assert.Equal("RefreshError", service.Error?.ResourceKey);
    }

    [Fact]
    public async Task RefreshFailureKeepsTheLastSuccessfulContainersVisible()
    {
        var client = new RecordingClient();
        var service = new ContainerService(client, action => action(), new UnusedShellLauncher());
        await service.RefreshAsync();
        var loadedContainer = Assert.Single(service.Containers);

        client.ListError = new InvalidOperationException("temporary failure");
        await service.RefreshAsync();

        Assert.True(service.HasRefreshed);
        Assert.False(service.IsRefreshing);
        Assert.Same(loadedContainer, Assert.Single(service.Containers));
        Assert.Equal("RefreshError", service.Error?.ResourceKey);
    }

    [Fact]
    public void ActiveRefreshIntervalTracksSavedSetting()
    {
        using var directory = new TemporaryDirectory();
        var settings = new AppSettings(Path.Combine(directory.Path, "settings.json"));
        var polling = new ContainerPolling(
            new ContainerService(new RecordingClient(), action => action(), new UnusedShellLauncher()),
            settings);

        Assert.Equal(TimeSpan.FromSeconds(10), polling.ActiveRefreshInterval);
        settings.SetRefreshIntervalSeconds(30);
        Assert.Equal(TimeSpan.FromSeconds(30), polling.ActiveRefreshInterval);
    }

    [Fact]
    public void StatsRefreshIntervalTracksSavedSettingIndependently()
    {
        using var directory = new TemporaryDirectory();
        var settings = new AppSettings(Path.Combine(directory.Path, "settings.json"));
        var polling = new ContainerPolling(
            new ContainerService(new RecordingClient(), action => action(), new UnusedShellLauncher()),
            settings);

        Assert.Equal(TimeSpan.FromSeconds(1), polling.StatsRefreshInterval);
        settings.SetStatsIntervalSeconds(30);
        Assert.Equal(TimeSpan.FromSeconds(30), polling.StatsRefreshInterval);
        Assert.Equal(TimeSpan.FromSeconds(10), polling.ActiveRefreshInterval);
    }

    private sealed class RecordingClient : IWslcClient
    {
        public int Calls { get; private set; }
        public Exception? ListError { get; set; }
        public IReadOnlyDictionary<string, ContainerDiagnostics> Diagnostics { get; set; } =
            new Dictionary<string, ContainerDiagnostics>(StringComparer.Ordinal);
        public Exception? DiagnosticsError { get; set; }
        public Task<IReadOnlyDictionary<string, ContainerDiagnostics>>? PendingDiagnostics { get; set; }

        public Task<IReadOnlyList<ContainerInfo>> ListContainersAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return ListError is { } error
                ? Task.FromException<IReadOnlyList<ContainerInfo>>(error)
                : Task.FromResult<IReadOnlyList<ContainerInfo>>(
                    [new("id", "name", "image", ContainerState.Running)]);
        }

        public Task<IReadOnlyDictionary<string, ContainerDiagnostics>> GetContainerDiagnosticsAsync(
            IReadOnlyCollection<string> ids,
            CancellationToken cancellationToken = default) =>
            DiagnosticsError is { } error
                ? Task.FromException<IReadOnlyDictionary<string, ContainerDiagnostics>>(error)
                : PendingDiagnostics ?? Task.FromResult(Diagnostics);

        public Task<ContainerUsage> GetContainerUsageAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ContainerDetails> GetContainerDetailsAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task StartContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task StopContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RestartContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RemoveContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedShellLauncher : IContainerShellLauncher
    {
        public void OpenShell(string containerId, ContainerTerminal terminal) =>
            throw new InvalidOperationException("Shell launch is not expected in polling tests.");
    }

    private sealed class BlockingClient : IWslcClient
    {
        private readonly TaskCompletionSource<IReadOnlyList<ContainerInfo>> _result = new();
        public int Calls { get; private set; }
        public CancellationToken Token { get; private set; }

        public Task<IReadOnlyList<ContainerInfo>> ListContainersAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            Token = cancellationToken;
            return _result.Task;
        }

        public Task<IReadOnlyDictionary<string, ContainerDiagnostics>> GetContainerDiagnosticsAsync(
            IReadOnlyCollection<string> ids,
            CancellationToken cancellationToken = default) =>
            NoDiagnosticsAsync();

        public Task<ContainerUsage> GetContainerUsageAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ContainerDetails> GetContainerDetailsAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task StartContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task StopContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RestartContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RemoveContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void Complete() => _result.SetResult(
            [new("id", "name", "image", ContainerState.Running)]);
    }

    private sealed class ReopeningClient : IWslcClient
    {
        private readonly TaskCompletionSource<IReadOnlyList<ContainerInfo>> _first = new();
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }

        public Task<IReadOnlyList<ContainerInfo>> ListContainersAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Calls == 1)
            {
                return _first.Task;
            }

            SecondStarted.SetResult();
            return Task.FromResult<IReadOnlyList<ContainerInfo>>([]);
        }

        public Task<IReadOnlyDictionary<string, ContainerDiagnostics>> GetContainerDiagnosticsAsync(
            IReadOnlyCollection<string> ids,
            CancellationToken cancellationToken = default) =>
            NoDiagnosticsAsync();

        public Task<ContainerUsage> GetContainerUsageAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ContainerDetails> GetContainerDetailsAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task StartContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task StopContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RestartContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RemoveContainerAsync(string id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public void CompleteFirst() => _first.SetResult([]);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "WesslPollingTests",
            Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    private static Task<IReadOnlyDictionary<string, ContainerDiagnostics>> NoDiagnosticsAsync() =>
        Task.FromResult<IReadOnlyDictionary<string, ContainerDiagnostics>>(
            new Dictionary<string, ContainerDiagnostics>(StringComparer.Ordinal));
}
