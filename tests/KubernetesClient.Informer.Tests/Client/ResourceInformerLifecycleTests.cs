// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using k8s;
using k8s.Autorest;
using k8s.Models;
using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using KubernetesClient.Informer.Common;
using KubernetesClient.Informer.Tests.TestCluster;
using KubernetesClient.Informer.Tests.TestCluster.Models;

namespace KubernetesClient.Informer.Client.Tests;

public class ResourceInformerLifecycleTests
{
    [Fact]
    public async Task RunAsyncThrowsWhenCancellationIsAlreadyRequested()
    {
        using var informer = CreateInformer();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => informer.RunAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RunAsyncStopsWaitingForStartWatchingWhenCancellationIsRequested()
    {
        using var informer = CreateInformer();
        using var cancellation = new CancellationTokenSource();
        var runTask = informer.RunAsync(cancellation.Token);

        Assert.False(runTask.IsCompleted);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RunAsyncCancellationBeforeInitialListTerminatesReadiness()
    {
        using var informer = CreateInformer();
        using var cancellation = new CancellationTokenSource();
        var runTask = informer.RunAsync(cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => informer.ReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RegistrationAfterRunStopsBeforeInitialSyncCannotBecomeReady()
    {
        using var informer = CreateInformer();
        using var cancellation = new CancellationTokenSource();
        var runTask = informer.RunAsync(cancellation.Token);
        cancellation.Cancel();
        informer.StartWatching();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        using var registration = informer.Register((ResourceInformerCallback<V1Pod>)((_, _) => { }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => registration.ReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ConcurrentRunAsyncCallsAreRejected()
    {
        using var informer = CreateInformer();
        using var cancellation = new CancellationTokenSource();
        var runTask = informer.RunAsync(cancellation.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => informer.RunAsync(CancellationToken.None));

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void RegisterRejectsNullCallback()
    {
        using var informer = CreateInformer();

        Assert.Throws<ArgumentNullException>(
            () => informer.Register((ResourceInformerCallback<V1Pod>)null!));
        Assert.Throws<ArgumentNullException>(
            () => informer.Register((ResourceInformerCallback<IKubernetesObject<V1ObjectMeta>>)null!));
    }

    [Fact]
    public async Task RunInfinitePassesCancellationTokenToRunAsync()
    {
        using var cancellation = new CancellationTokenSource();
        using var informer = new CancellationAwareInformer();
        var runTask = informer.RunInfinite(cancellation.Token);

        await informer.TokenObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        // RunInfinite links the caller's token with the hosted-service lifetime, so the token
        // handed to RunAsync is a linked token that stays cancellable from either source.
        Assert.True(informer.ObservedToken.CanBeCanceled);
        Assert.False(informer.ObservedToken.IsCancellationRequested);

        cancellation.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(informer.ObservedToken.IsCancellationRequested);
    }

    [Fact]
    public async Task DisposeStopsRunInfinite()
    {
        using var informer = new CancellationAwareInformer();
        var runTask = informer.RunInfinite(CancellationToken.None);

        await informer.TokenObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        informer.Dispose();

        // RunInfinite treats a linked-token cancellation as a clean stop and returns normally.
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ResourceInformerStatus.Stopped, informer.Status);
    }

    [Fact]
    public async Task RunInfiniteStopsWhenCancellationIsRequested()
    {
        using var cancellation = new CancellationTokenSource();
        using var informer = new CancellationAwareInformer();
        var runTask = informer.RunInfinite(cancellation.Token);

        await informer.TokenObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(1, informer.RunCount);
        Assert.Equal(ResourceInformerStatus.Stopped, informer.Status);
    }

    [Fact]
    public void DisposeCanBeCalledMoreThanOnce()
    {
        using var informer = CreateInformer();

        informer.Dispose();
        informer.Dispose();
    }

    [Fact]
    public void RegistrationCanBeDisposedMoreThanOnce()
    {
        using var informer = CreateInformer();
        var registration = informer.Register((ResourceInformerCallback<V1Pod>)((_, _) => { }));

        registration.Dispose();
        registration.Dispose();
    }

    [Fact]
    public void RegisterAfterInformerDisposalThrows()
    {
        using var informer = CreateInformer();
        informer.Dispose();

        Assert.Throws<ObjectDisposedException>(
            () => informer.Register((ResourceInformerCallback<V1Pod>)((_, _) => { })));
    }

    [Fact]
    public async Task DisposeDoesNotInvalidateReadinessSignal()
    {
        using var informer = CreateInformer();
        var readiness = informer.ReadyAsync(CancellationToken.None);

        Assert.False(readiness.IsCompleted);
        informer.Dispose();
        Assert.False(readiness.IsCompleted);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => informer.ReadyAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DisposeCancelsAnActiveRun()
    {
        using var informer = new DisposableAwareInformer();
        await informer.StartAsync(CancellationToken.None);
        await informer.RunStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        informer.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => informer.RunTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StopAsyncWaitsForInFlightCallbacks()
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWatchStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var clusterHost = new TestClusterHostBuilder().Build();
        clusterHost.Cluster.WatchStreamGate = releaseWatchStream.Task;
        clusterHost.Cluster.WatchEvents.Add(new WatchEvent
        {
            Type = "ADDED",
            Resource = new ResourceObject
            {
                ApiVersion = "v1",
                Kind = "Pod",
                Metadata = new V1ObjectMeta
                {
                    Name = "live",
                    NamespaceProperty = "default",
                    ResourceVersion = "1",
                },
            },
        });
        await clusterHost.StartAsync(cancellation.Token);

        using var informer = new ResourceInformer<V1Pod>(
            clusterHost.Client,
            Mock.Of<IHostApplicationLifetime>(),
            NullLogger<ResourceInformer<V1Pod>>.Instance);
        using var registration = informer.Register((ResourceInformerCallback<V1Pod>)((_, _) =>
        {
            callbackStarted.TrySetResult();
            releaseCallback.Task.GetAwaiter().GetResult();
        }));

        await informer.StartAsync(cancellation.Token);
        informer.StartWatching();
        await registration.ReadyAsync(cancellation.Token).DefaultTimeout();
        await callbackStarted.Task.WaitAsync(cancellation.Token).DefaultTimeout();

        var stopTask = informer.StopAsync(cancellation.Token);
        try
        {
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.False(stopTask.IsCompleted);
        }
        finally
        {
            releaseCallback.TrySetResult();
            releaseWatchStream.TrySetResult();
        }

        await stopTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(ResourceInformerStatus.Stopped, informer.Status);
    }

    [Fact]
    public async Task RunInfiniteDoesNotRetryWhenDependencyUsesAnotherCancellationToken()
    {
        using var cancellation = new CancellationTokenSource();
        using var dependencyCancellation = new CancellationTokenSource();
        var logger = new RecordingLogger();
        using var informer = new UnexpectedCancellationInformer(logger, dependencyCancellation.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => informer.RunInfinite(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.False(logger.RetryWasLogged);
        Assert.Equal(ResourceInformerStatus.Faulted, informer.Status);
    }

    [Fact]
    public async Task RunInfiniteRetriesUnexpectedRunFailureAfterBackoff()
    {
        using var cancellation = new CancellationTokenSource();
        var timeProvider = new TestTimeProvider();
        var logger = new RecordingLogger();
        using var informer = new RetryOnceInformer(timeProvider, logger);

        var runTask = informer.RunInfinite(cancellation.Token);
        await timeProvider.WaitForTimerCountAsync(1, cancellation.Token).DefaultTimeout();

        var backoff = timeProvider.GetTimerDueTime(0);
        Assert.InRange(backoff, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(1500));
        timeProvider.FireTimer(0);
        await informer.SecondRunStarted.Task.WaitAsync(cancellation.Token).DefaultTimeout();

        cancellation.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(2, informer.RunCount);
        Assert.Equal(ResourceInformerStatus.Stopped, informer.Status);
        var retryLog = Assert.Single(logger.Entries, entry => entry.EventId.Id == 110);
        Assert.Equal(LogLevel.Error, retryLog.LogLevel);
        Assert.IsType<InvalidOperationException>(retryLog.Exception);
        Assert.DoesNotContain(logger.Entries, entry => entry.EventId.Id == 109 && entry.LogLevel == LogLevel.Error);
    }

    [Fact]
    public async Task RunInfiniteContinuesAfterACompletedRun()
    {
        using var cancellation = new CancellationTokenSource();
        using var informer = new NormallyCompletingInformer();

        var runTask = informer.RunInfinite(cancellation.Token);
        await informer.SecondRunStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        cancellation.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(2, informer.RunCount);
        Assert.Equal(ResourceInformerStatus.Stopped, informer.Status);
    }

    [Fact]
    public async Task RunInfiniteRetriesTransientRunFailure()
    {
        using var cancellation = new CancellationTokenSource();
        var timeProvider = new TestTimeProvider();
        using var informer = new TransientFailureOnceInformer(timeProvider);

        var runTask = informer.RunInfinite(cancellation.Token);
        await timeProvider.WaitForTimerCountAsync(1, cancellation.Token).DefaultTimeout();
        timeProvider.FireTimer(0);
        await informer.SecondRunStarted.Task.WaitAsync(cancellation.Token).DefaultTimeout();

        cancellation.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(2, informer.RunCount);
        Assert.Equal(ResourceInformerStatus.Stopped, informer.Status);
    }

    [Fact]
    public async Task RunInfiniteRetriesTransientHttpOperationFailure()
    {
        using var cancellation = new CancellationTokenSource();
        var timeProvider = new TestTimeProvider();
        using var informer = new HttpOperationFailureOnceInformer(timeProvider);

        var runTask = informer.RunInfinite(cancellation.Token);
        await timeProvider.WaitForTimerCountAsync(1, cancellation.Token).DefaultTimeout();
        timeProvider.FireTimer(0);
        await informer.SecondRunStarted.Task.WaitAsync(cancellation.Token).DefaultTimeout();

        cancellation.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(2, informer.RunCount);
        Assert.Equal(ResourceInformerStatus.Stopped, informer.Status);
    }

    [Fact]
    public async Task RunInfiniteFaultsAfterThreeConsecutiveUnexpectedFailures()
    {
        using var cancellation = new CancellationTokenSource();
        var timeProvider = new TestTimeProvider();
        using var informer = new AlwaysFailingInformer(timeProvider);

        var runTask = informer.RunInfinite(cancellation.Token);
        await timeProvider.WaitForTimerCountAsync(1, cancellation.Token).DefaultTimeout();
        timeProvider.FireTimer(0);
        await timeProvider.WaitForTimerCountAsync(2, cancellation.Token).DefaultTimeout();
        timeProvider.FireTimer(1);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runTask.DefaultTimeout());
        Assert.Equal("Persistent run failure.", error.Message);
        Assert.Equal(3, informer.RunCount);
        Assert.Equal(ResourceInformerStatus.Faulted, informer.Status);
    }

    [Fact]
    public async Task RunInfiniteTreatsFailureAfterCallerCancellationAsAStop()
    {
        using var cancellation = new CancellationTokenSource();
        using var informer = new CancellationFailureInformer();

        var runTask = informer.RunInfinite(cancellation.Token);
        await informer.RunStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Cancel();

        await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(ResourceInformerStatus.Stopped, informer.Status);
    }

    [Fact]
    public async Task RunInfiniteRejectsDisposedInformer()
    {
        var informer = new CancellationAwareInformer();
        informer.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => informer.RunInfinite(CancellationToken.None));
    }

    [Fact]
    public async Task RunInfiniteWithPreCanceledTokenDoesNotStartRunAsync()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var informer = new CancellationAwareInformer();

        await informer.RunInfinite(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(0, informer.RunCount);
        Assert.Equal(ResourceInformerStatus.Stopped, informer.Status);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => informer.ReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ConcurrentRunInfiniteCallsAreRejected()
    {
        using var cancellation = new CancellationTokenSource();
        using var informer = new CancellationAwareInformer();
        var runTask = informer.RunInfinite(cancellation.Token);
        await informer.TokenObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => informer.RunInfinite(CancellationToken.None));

        cancellation.Cancel();
        await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, informer.RunCount);
    }

    [Fact]
    public async Task RunInfiniteIsRejectedWhileRunAsyncIsActive()
    {
        using var cancellation = new CancellationTokenSource();
        using var informer = CreateInformer();
        var runTask = informer.RunAsync(cancellation.Token);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => informer.RunInfinite(CancellationToken.None));

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    private static ResourceInformer<V1Pod> CreateInformer()
    {
        return new ResourceInformer<V1Pod>(
            new Mock<IKubernetes>().Object,
            new Mock<IHostApplicationLifetime>().Object,
            NullLogger<ResourceInformer<V1Pod>>.Instance);
    }

    private sealed class CancellationAwareInformer : ResourceInformer<V1Pod>
    {
        public CancellationAwareInformer()
            : base(
                new Mock<IKubernetes>().Object,
                new Mock<IHostApplicationLifetime>().Object,
                NullLogger<ResourceInformer<V1Pod>>.Instance)
        {
        }

        public TaskCompletionSource TokenObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken ObservedToken { get; private set; }

        public int RunCount { get; private set; }

        public override async Task RunAsync(CancellationToken cancellationToken)
        {
            RunCount++;
            ObservedToken = cancellationToken;
            TokenObserved.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class RetryOnceInformer : ResourceInformer<V1Pod>
    {
        private int _runCount;

        public RetryOnceInformer(TimeProvider timeProvider, ILogger<ResourceInformer<V1Pod>> logger)
            : base(
                new Mock<IKubernetes>().Object,
                new Mock<IHostApplicationLifetime>().Object,
                logger,
                timeProvider: timeProvider)
        {
        }

        public int RunCount => Volatile.Read(ref _runCount);

        public TaskCompletionSource SecondRunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task RunAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _runCount) == 1)
            {
                throw new InvalidOperationException("Initial connection failed.");
            }

            SecondRunStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class NormallyCompletingInformer : ResourceInformer<V1Pod>
    {
        private int _runCount;

        public NormallyCompletingInformer()
            : base(
                new Mock<IKubernetes>().Object,
                new Mock<IHostApplicationLifetime>().Object,
                NullLogger<ResourceInformer<V1Pod>>.Instance)
        {
        }

        public int RunCount => Volatile.Read(ref _runCount);

        public TaskCompletionSource SecondRunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task RunAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _runCount) == 1)
            {
                return;
            }

            SecondRunStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class TransientFailureOnceInformer : ResourceInformer<V1Pod>
    {
        private int _runCount;

        public TransientFailureOnceInformer(TimeProvider timeProvider)
            : base(
                new Mock<IKubernetes>().Object,
                new Mock<IHostApplicationLifetime>().Object,
                NullLogger<ResourceInformer<V1Pod>>.Instance,
                timeProvider: timeProvider)
        {
        }

        public int RunCount => Volatile.Read(ref _runCount);

        public TaskCompletionSource SecondRunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task RunAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _runCount) == 1)
            {
                throw new HttpRequestException("Transient transport failure.");
            }

            SecondRunStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class HttpOperationFailureOnceInformer : ResourceInformer<V1Pod>
    {
        private int _runCount;

        public HttpOperationFailureOnceInformer(TimeProvider timeProvider)
            : base(
                new Mock<IKubernetes>().Object,
                new Mock<IHostApplicationLifetime>().Object,
                NullLogger<ResourceInformer<V1Pod>>.Instance,
                timeProvider: timeProvider)
        {
        }

        public int RunCount => Volatile.Read(ref _runCount);

        public TaskCompletionSource SecondRunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task RunAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _runCount) == 1)
            {
                throw new HttpOperationException("Transient HTTP operation failure.")
                {
                    Response = new HttpResponseMessageWrapper(
                        new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                        string.Empty),
                };
            }

            SecondRunStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class AlwaysFailingInformer : ResourceInformer<V1Pod>
    {
        private int _runCount;

        public AlwaysFailingInformer(TimeProvider timeProvider)
            : base(
                new Mock<IKubernetes>().Object,
                new Mock<IHostApplicationLifetime>().Object,
                NullLogger<ResourceInformer<V1Pod>>.Instance,
                timeProvider: timeProvider)
        {
        }

        public int RunCount => Volatile.Read(ref _runCount);

        public override Task RunAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runCount);
            throw new InvalidOperationException("Persistent run failure.");
        }
    }

    private sealed class CancellationFailureInformer : ResourceInformer<V1Pod>
    {
        public CancellationFailureInformer()
            : base(
                new Mock<IKubernetes>().Object,
                new Mock<IHostApplicationLifetime>().Object,
                NullLogger<ResourceInformer<V1Pod>>.Instance)
        {
        }

        public TaskCompletionSource RunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task RunAsync(CancellationToken cancellationToken)
        {
            RunStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw new InvalidOperationException("Cancellation exposed a shutdown failure.");
            }
        }
    }

    private sealed class DisposableAwareInformer : ResourceInformer<V1Pod>
    {
        private Task? _runTask;

        public DisposableAwareInformer()
            : base(
                new Mock<IKubernetes>().Object,
                new Mock<IHostApplicationLifetime>().Object,
                NullLogger<ResourceInformer<V1Pod>>.Instance)
        {
        }

        public TaskCompletionSource RunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task RunTask => _runTask ?? throw new InvalidOperationException("The informer has not started.");

        public override Task RunAsync(CancellationToken cancellationToken)
        {
            _runTask = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            RunStarted.TrySetResult();
            return _runTask;
        }
    }

    private sealed class UnexpectedCancellationInformer : ResourceInformer<V1Pod>
    {
        private readonly CancellationToken _dependencyCancellationToken;

        public UnexpectedCancellationInformer(
            ILogger<ResourceInformer<V1Pod>> logger,
            CancellationToken dependencyCancellationToken)
            : base(
                new Mock<IKubernetes>().Object,
                new Mock<IHostApplicationLifetime>().Object,
                logger)
        {
            _dependencyCancellationToken = dependencyCancellationToken;
        }

        public override Task RunAsync(CancellationToken cancellationToken)
        {
            throw new OperationCanceledException(_dependencyCancellationToken);
        }
    }

    private sealed class RecordingLogger : ILogger<ResourceInformer<V1Pod>>
    {
        private readonly object _sync = new();
        private readonly List<RecordedLog> _entries = [];

        public bool RetryWasLogged { get; private set; }

        public IReadOnlyList<RecordedLog> Entries
        {
            get
            {
                lock (_sync)
                {
                    return _entries.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            => NullLogger.Instance.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_sync)
            {
                _entries.Add(new RecordedLog(logLevel, eventId, exception, message));
                if (message.StartsWith("Retrying ", StringComparison.Ordinal))
                {
                    RetryWasLogged = true;
                }
            }
        }
    }

    private sealed record RecordedLog(LogLevel LogLevel, EventId EventId, Exception? Exception, string Message);
}
