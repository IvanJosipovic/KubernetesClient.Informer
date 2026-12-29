// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using KubernetesClient.Informer.Hosting;
using KubernetesClient.Informer.Rate;
using System.ComponentModel;

namespace KubernetesClient.Informer.Client;

/// <summary>
/// Class ResourceInformer.
/// Implements the <see cref="IResourceInformer{TResource}" />.
/// Implements the <see cref="IDisposable" />.
/// </summary>
/// <typeparam name="TResource">The type of the t resource.</typeparam>
/// <seealso cref="IResourceInformer{TResource}" />
/// <seealso cref="IDisposable" />
public partial class ResourceInformer<TResource> : BackgroundHostedService, INotifyPropertyChanged, IResourceInformer<TResource>
    where TResource : class, IKubernetesObject<V1ObjectMeta>, new()
{
    private static readonly TimeSpan HealthyWatchDuration = TimeSpan.FromMinutes(1);
    private const int WatchListBootstrapTimeoutSeconds = 30;
    private const string InitialEventsEndAnnotation = "k8s.io/initial-events-end";
    private const int MaxConsecutiveUnexpectedRunFailures = 3;
    private static readonly long IdleWatchReconnectTicks = TimeSpan.FromMinutes(9.5).Ticks;

    private readonly object _sync = new();
    private readonly GroupApiVersionKind _groupApiVersionKind;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _start = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ResourceSelector<TResource>? _selector;
    private ImmutableList<Registration> _registrations = [];
    private Dictionary<NamespacedName, TResource> _cache = [];
    private string? _lastResourceVersion;
    private readonly TimeProvider _timeProvider;
    private int _status = (int)ResourceInformerStatus.NotStarted;
    private int? _timeoutSeconds;
    private readonly int _resourceListLimit;
    private bool _disposed;
    private bool _initialListCompleted;
    private bool _lastResourceVersionUnavailable;
    private int _runActive;
    private int _runInfiniteActive;
    private readonly AsyncLocal<bool> _runInfiniteInvocation = new();

    /// <summary>
    /// Occurs when a property value changes.
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc/>
    public string? Namespace { get; }

    /// <inheritdoc/>
    public ResourceInformerStatus Status
    {
        get => (ResourceInformerStatus)Volatile.Read(ref _status);
        private set
        {
            if (Interlocked.Exchange(ref _status, (int)value) == (int)value)
            {
                return;
            }

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResourceInformer{TResource}" /> class.
    /// </summary>
    /// <param name="client">The client.</param>
    /// <param name="hostApplicationLifetime">The host application lifetime.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="selector">A resource selector for (optionally) filtering the list of resources.</param>
    /// <param name="namespace">The Namespace to scope the informer.</param>
    /// <param name="timeoutSeconds">The non-negative timeout in seconds for list and watch operations.</param>
    /// <param name="resourceListLimit">The maximum number of resources to request in each list page.</param>
    /// <param name="groupApiVersionKind">The resource group, API version, kind, and plural name to use when accessing the Kubernetes API.</param>
    /// <param name="timeProvider">The time provider used for retry delays and watch timeouts.</param>
    public ResourceInformer(
        IKubernetes client,
        IHostApplicationLifetime hostApplicationLifetime,
        ILogger<ResourceInformer<TResource>> logger,
        ResourceSelector<TResource>? selector = null,
        string? @namespace = null,
        int resourceListLimit = 1000,
        int? timeoutSeconds = null,
        GroupApiVersionKind? groupApiVersionKind = null,
        TimeProvider? timeProvider = null)
        : base(hostApplicationLifetime, logger)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(resourceListLimit);
        if (timeoutSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeoutSeconds),
                timeoutSeconds,
                "The timeout must be zero or greater.");
        }

        Client = client;
        _selector = selector;
        Namespace = @namespace;
        _groupApiVersionKind = groupApiVersionKind ?? GroupApiVersionKind.From<TResource>();
        _timeoutSeconds = timeoutSeconds;
        _resourceListLimit = resourceListLimit;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    private enum EventType
    {
        SynchronizeStarted = 101,
        SynchronizeComplete = 102,
        WatchingResource = 103,
        ReceivedError = 104,
        WatchingStopped = 105,
        InformerWatchEvent = 106,
        DisposingToReconnect = 107,
        IgnoringError = 108,
        WatchingFailed = 109,
        WatchingRetryScheduled = 110,
        CallbackFailed = 111,
        RegistrationBacklog = 112,
    }

    private static readonly Action<ILogger, string, Exception?> WatchingStoppedLog = LoggerMessage.Define<string>(
        LogLevel.Information,
        EventId(EventType.WatchingStopped),
        "Stopped watching {ResourceType} resources from API server.");
    private static readonly Action<ILogger, string, Exception?> WatchingFailedLog = LoggerMessage.Define<string>(
        LogLevel.Error,
        EventId(EventType.WatchingFailed),
        "Failed while watching {ResourceType} resources from API server.");
    private static readonly Action<ILogger, string, TimeSpan, Exception?> RetryScheduledWarningLog = LoggerMessage.Define<string, TimeSpan>(
        LogLevel.Warning,
        EventId(EventType.WatchingRetryScheduled),
        "Retrying {ResourceType} in {RetryDelay} after a failure.");
    private static readonly Action<ILogger, string, TimeSpan, Exception?> RetryScheduledErrorLog = LoggerMessage.Define<string, TimeSpan>(
        LogLevel.Error,
        EventId(EventType.WatchingRetryScheduled),
        "Retrying {ResourceType} in {RetryDelay} after a failure.");
    private static readonly Action<ILogger, string, TimeSpan, Exception?> ExpiredResourceVersionLog = LoggerMessage.Define<string, TimeSpan>(
        LogLevel.Information,
        EventId(EventType.ReceivedError),
        "Resource version expired for {ResourceType}; retrying with a full relist in {RetryDelay}.");
    private static readonly Action<ILogger, string, int?, TimeSpan, Exception?> ListWatchFailureWarningLog = LoggerMessage.Define<string, int?, TimeSpan>(
        LogLevel.Warning,
        EventId(EventType.ReceivedError),
        "List/watch for {ResourceType} failed with status code {StatusCode}; retrying in {RetryDelay}.");
    private static readonly Action<ILogger, string, int?, TimeSpan, Exception?> ListWatchFailureErrorLog = LoggerMessage.Define<string, int?, TimeSpan>(
        LogLevel.Error,
        EventId(EventType.ReceivedError),
        "List/watch for {ResourceType} failed with status code {StatusCode}; retrying in {RetryDelay}.");
    private static readonly Action<ILogger, string, string?, Exception?> SynchronizeStartedWithSelectorLog = LoggerMessage.Define<string, string?>(
        LogLevel.Information,
        EventId(EventType.SynchronizeStarted),
        "Started synchronizing {ResourceType} resources from API server with field selector '{FieldSelector}'.");
    private static readonly Action<ILogger, string, Exception?> SynchronizeStartedLog = LoggerMessage.Define<string>(
        LogLevel.Information,
        EventId(EventType.SynchronizeStarted),
        "Started synchronizing {ResourceType} resources from API server.");
    private static readonly Action<ILogger, string, Exception?> SynchronizeCompleteLog = LoggerMessage.Define<string>(
        LogLevel.Information,
        EventId(EventType.SynchronizeComplete),
        "Completed synchronizing {ResourceType} resources from API server.");
    private static readonly Action<ILogger, string, string?, Exception?> WatchingResourceLog = LoggerMessage.Define<string, string?>(
        LogLevel.Information,
        EventId(EventType.WatchingResource),
        "Watching {ResourceType} starting from resource version {ResourceVersion}.");
    private static readonly Action<ILogger, string, Exception?> DisposingWatcherLog = LoggerMessage.Define<string>(
        LogLevel.Debug,
        EventId(EventType.DisposingToReconnect),
        "Disposing watcher for {ResourceType} to cause reconnect.");
    private static readonly Action<ILogger, string, WatchEventType, string?, string?, string?, string?, Exception?> InformerWatchEventLog = LoggerMessage.Define<string, WatchEventType, string?, string?, string?, string?>(
        LogLevel.Debug,
        EventId(EventType.InformerWatchEvent),
        "Informer {ResourceType} received {WatchEventType} notification for {ItemKind}/{ItemName}.{ItemNamespace} at resource version {ResourceVersion}");
    private static readonly Action<ILogger, string, Exception?> CallbackFailedLog = LoggerMessage.Define<string>(
        LogLevel.Error,
        EventId(EventType.CallbackFailed),
        "ResourceInformerCallback for {ResourceType} failed; removing its registration.");
    private static readonly Action<ILogger, string, int, Exception?> RegistrationBacklogLog = LoggerMessage.Define<string, int>(
        LogLevel.Error,
        EventId(EventType.RegistrationBacklog),
        "Registration for {ResourceType} exceeded the queued-notification limit of {Limit}; removing the registration.");
    /// <summary>Gets the Kubernetes API client used by this informer.</summary>
    protected IKubernetes Client { get; init; }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_sync)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    foreach (var registration in _registrations)
                    {
                        registration.Complete();
                    }

                    _registrations = [];
                }
            }
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    public void StartWatching()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (Status == ResourceInformerStatus.NotStarted)
            {
                Status = ResourceInformerStatus.Starting;
            }

            _start.TrySetResult();
        }
    }

    /// <inheritdoc/>
    public virtual IResourceInformerRegistration Register(ResourceInformerCallback<TResource> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        Registration registration;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            registration = new Registration(this, callback, waitForInformerSync: !_initialListCompleted);
            _registrations = _registrations.Add(registration);

            if (_initialListCompleted)
            {
                // The initial snapshot is queued before Start so its order is preserved.
                // It is exempt from the live-event backlog limit so large caches are not truncated.
                foreach (var resource in _cache.Values)
                {
                    registration.EnqueueInitial(WatchEventType.Added, CloneResource(resource));
                }

                registration.EnqueueReady();
            }

            registration.Start();
        }

        return registration;
    }

    /// <inheritdoc/>
    public IResourceInformerRegistration Register(ResourceInformerCallback<IKubernetesObject<V1ObjectMeta>> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);

        return Register((ResourceInformerCallback<TResource>)((eventType, resource) => callback(eventType, resource)));
    }

    /// <inheritdoc/>
    public virtual async Task ReadyAsync(CancellationToken cancellationToken)
    {
        await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ImmutableList<Registration> registrations;
            lock (_sync)
            {
                registrations = _registrations;
                foreach (var registration in registrations)
                {
                    registration.Complete();
                }
            }

            await Task.WhenAll(registrations.Select(registration => registration.Completion))
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public override async Task RunAsync(CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (_runActive != 0 || (_runInfiniteActive != 0 && !_runInfiniteInvocation.Value))
            {
                throw new InvalidOperationException("The informer is already running.");
            }

            _runActive = 1;
        }

        var isRunInfiniteInvocation = _runInfiniteInvocation.Value;

        try
        {
            await RunCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                _runActive = 0;
            }
        }

        async Task RunCoreAsync(CancellationToken runCancellationToken)
        {
            using var activity = InformerDiagnostics.ActivitySource.StartActivity(nameof(RunAsync), ActivityKind.Consumer);
            SetResourceTags(activity);
            Status = ResourceInformerStatus.Starting;

            try
            {
                await _start.Task.WaitAsync(runCancellationToken).ConfigureAwait(false);

                await RunListWatchAsync(runCancellationToken).ConfigureAwait(true);

                // The reconnect loop ends as soon as cancellation is requested, which can happen
                // between two iterations without any awaited operation throwing. Surface that
                // cancellation here so RunAsync always reports it to its caller.
                runCancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (runCancellationToken.IsCancellationRequested)
            {
                if (!isRunInfiniteInvocation)
                {
                    _ready.TrySetCanceled(runCancellationToken);
                }

                Status = ResourceInformerStatus.Stopped;
                WatchingStoppedLog(Logger, typeof(TResource).Name, null);
                throw;
            }
            catch (Exception error) when (runCancellationToken.IsCancellationRequested)
            {
                // Shutdown wins over any in-flight request failure. A disposal error or a late
                // HTTP response that arrives just after cancellation is not a watch fault.
                if (!isRunInfiniteInvocation)
                {
                    _ready.TrySetCanceled(runCancellationToken);
                }

                Status = ResourceInformerStatus.Stopped;
                WatchingStoppedLog(Logger, typeof(TResource).Name, error);
                throw new OperationCanceledException(
                    "The watch stopped while a request was in flight.",
                    error,
                    runCancellationToken);
            }
            catch (Exception error)
            {
                if (!isRunInfiniteInvocation)
                {
                    _ready.TrySetException(error);
                }

                Status = ResourceInformerStatus.Faulted;
                InformerDiagnostics.RecordException(activity, error);
                if (!isRunInfiniteInvocation || error is OperationCanceledException)
                {
                    WatchingFailedLog(Logger, typeof(TResource).Name, error);
                }
                throw;
            }
        }
    }

    /// <inheritdoc/>
    public async Task RunInfinite(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Link the caller's token with the hosted-service run token so Disposing the informer
        // also stops a manually driven RunInfinite loop instead of leaving an orphan watch.
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            RunCancellationToken);
        var runToken = linkedCancellation.Token;

        lock (_sync)
        {
            if (_runActive != 0 || _runInfiniteActive != 0)
            {
                throw new InvalidOperationException("The informer is already running.");
            }

            _runInfiniteActive = 1;
        }

        try
        {
            StartWatching();
            var retryAttempt = 0;
            var unexpectedFailures = 0;

            while (!runToken.IsCancellationRequested)
            {
                try
                {
                    _runInfiniteInvocation.Value = true;
                    try
                    {
                        await RunAsync(runToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        _runInfiniteInvocation.Value = false;
                    }

                    retryAttempt = 0;
                    unexpectedFailures = 0;
                }
                catch (Exception error) when (!runToken.IsCancellationRequested
                    && error is not OperationCanceledException
                    && IsRetryable(error))
                {
                    // Unexpected (non-transient) exceptions are retried for resilience, but a
                    // persistently failing consumer must eventually fault instead of retrying
                    // forever with no Faulted transition.
                    if (IsTransientForRetry(error))
                    {
                        unexpectedFailures = 0;
                    }
                    else if (++unexpectedFailures >= MaxConsecutiveUnexpectedRunFailures)
                    {
                        throw;
                    }

                    Status = ResourceInformerStatus.Retrying;
                    var retryDelay = GetRetryDelay(error, retryAttempt++, _timeProvider);

                    var logLevel = GetFailureLogLevel(error, GetStatusCode(error));
                    var log = logLevel == LogLevel.Warning ? RetryScheduledWarningLog : RetryScheduledErrorLog;
                    log(Logger, typeof(TResource).Name, retryDelay, error);

                    await Task.Delay(retryDelay, _timeProvider, runToken).ConfigureAwait(false);
                }
            }

            _ready.TrySetCanceled(runToken);
            Status = ResourceInformerStatus.Stopped;
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            _ready.TrySetCanceled(runToken);
            Status = ResourceInformerStatus.Stopped;
        }
        catch (Exception error) when (runToken.IsCancellationRequested)
        {
            // A failure that lands after cancellation must not turn a clean shutdown into Faulted.
            _ready.TrySetCanceled(runToken);
            Status = ResourceInformerStatus.Stopped;
            WatchingStoppedLog(Logger, typeof(TResource).Name, error);
        }
        catch (Exception error)
        {
            _ready.TrySetException(error);
            Status = ResourceInformerStatus.Faulted;
            if (!IsRetryable(error))
            {
                WatchingFailedLog(Logger, typeof(TResource).Name, error);
            }

            throw;
        }
        finally
        {
            _runInfiniteInvocation.Value = false;
            lock (_sync)
            {
                _runInfiniteActive = 0;
            }
        }
    }

    private async Task RunListWatchAsync(CancellationToken cancellationToken)
    {
        var limiter = new Limiter(new Limit(0.2), 3, _timeProvider);
        var shouldSync = true;
        var firstSync = true;
        var watchListSupported = true;
        var retryAttempt = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (shouldSync)
                {
                    if (watchListSupported)
                    {
                        watchListSupported = await TryWatchListAsync(() =>
                        {
                            shouldSync = false;
                            firstSync = false;
                            Status = ResourceInformerStatus.Running;
                            _ready.TrySetResult();
                        }, cancellationToken).ConfigureAwait(true);
                    }

                    if (shouldSync)
                    {
                        await ListAsync(cancellationToken).ConfigureAwait(true);
                        shouldSync = false;
                    }
                }

                if (firstSync)
                {
                    Status = ResourceInformerStatus.Running;
                    _ready.TrySetResult();
                    firstSync = false;
                }

                Status = ResourceInformerStatus.Running;
                var watchStartedAt = _timeProvider.GetTimestamp();
                try
                {
                    await WatchAsync(cancellationToken).ConfigureAwait(true);
                }
                catch
                {
                    if (_timeProvider.GetElapsedTime(watchStartedAt) >= HealthyWatchDuration)
                    {
                        retryAttempt = 0;
                    }

                    throw;
                }

                Status = ResourceInformerStatus.Retrying;
                retryAttempt = 0;
            }
            catch (IOException ex) when (ex.InnerException is SocketException)
            {
                Status = ResourceInformerStatus.Retrying;
                await WaitBeforeRetryAsync(ex, retryAttempt++, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                Status = ResourceInformerStatus.Retrying;
                await WaitBeforeRetryAsync(ex, retryAttempt++, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (HttpRequestException ex)
            {
                // Failures from the WatchList bootstrap are handled in TryWatchListAsync and
                // become a LIST fallback. This catch covers the LIST and WATCH requests; a
                // non-retryable status there is a real failure and must fault the informer.
                if (!IsRetryable(ex))
                {
                    throw;
                }

                Status = ResourceInformerStatus.Retrying;
                await WaitBeforeRetryAsync(ex, retryAttempt++, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (HttpOperationException ex)
            {
                if (!IsRetryable(ex))
                {
                    throw;
                }

                Status = ResourceInformerStatus.Retrying;

                if (IsExpiredResourceVersion(ex))
                {
                    shouldSync = true;
                }

                await WaitBeforeRetryAsync(ex, retryAttempt++, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (KubernetesException ex)
            {
                if (!IsRetryable(ex))
                {
                    throw;
                }

                Status = ResourceInformerStatus.Retrying;

                // Resource version expiry requires a full re-sync so no updates are missed.
                if (IsExpiredResourceVersion(ex))
                {
                    shouldSync = true;
                }

                await WaitBeforeRetryAsync(ex, retryAttempt++, cancellationToken).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsTransientForRetry(ex))
            {
                Status = ResourceInformerStatus.Retrying;
                await WaitBeforeRetryAsync(ex, retryAttempt++, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // rate limiting the reconnect loop
            await limiter.WaitAsync(cancellationToken).ConfigureAwait(true);
        }
    }

    private static EventId EventId(EventType eventType) => new EventId((int)eventType, eventType.ToString());

    // The WatchList bootstrap is a short, one-shot operation. A long user-configured watch
    // timeout must not be inherited here, otherwise a stuck bootstrap delays the list fallback
    // for minutes. Short values are still honored.
    private int GetWatchListBootstrapTimeoutSeconds()
        => _timeoutSeconds is > 0
            ? Math.Min(_timeoutSeconds.Value, WatchListBootstrapTimeoutSeconds)
            : WatchListBootstrapTimeoutSeconds;

    private async Task<bool> TryWatchListAsync(Action initialSyncCompleted, CancellationToken cancellationToken)
    {
        using var activity = InformerDiagnostics.ActivitySource.StartActivity(nameof(TryWatchListAsync), ActivityKind.Client);
        SetResourceTags(activity);
        using var bootstrapTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bootstrapTimeout.CancelAfter(TimeSpan.FromSeconds(GetWatchListBootstrapTimeoutSeconds()));

        try
        {
            return await TryWatchListCoreAsync(initialSyncCompleted, activity, bootstrapTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "WatchList bootstrap timed out.");
            return false;
        }
        catch (MalformedWatchEventException)
        {
            // A damaged frame means the snapshot cannot be trusted. Fall back to a full list
            // rather than committing a partial cache and advancing the resource version.
            activity?.SetStatus(ActivityStatusCode.Error, "The WatchList stream contained a malformed event.");
            return false;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
            && ex is HttpRequestException or HttpOperationException or KubernetesException
                or IOException or JsonException)
        {
            // WatchList is a best-effort bootstrap: any API, transport, or parse failure must
            // fall back to LIST + WATCH. Only a failure of the fallback LIST should fault the
            // informer, because only LIST can say whether the resource itself is unavailable.
            activity?.SetStatus(ActivityStatusCode.Error, "WatchList bootstrap failed.");
            InformerDiagnostics.RecordException(activity, ex);
            return false;
        }
    }

    private async Task<bool> TryWatchListCoreAsync(
        Action initialSyncCompleted,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        HttpOperationResponse<TResource>? watchListResponse;
        try
        {
            watchListResponse = await CreateWatchListResponseAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (WatchListUnsupportedException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "The API server rejected sendInitialEvents.");
            return false;
        }

        if (watchListResponse is null)
        {
            return false;
        }

        using (watchListResponse)
        using (watchListResponse.Request)
        {
            var initialItems = new List<TResource>();
            var nextCache = new Dictionary<NamespacedName, TResource>();

            await foreach (var (eventType, resource) in ReadWatchEventsAsync(
                watchListResponse.Response.Content,
                cancellationToken).ConfigureAwait(false))
            {
                if (eventType == WatchEventType.Bookmark)
                {
                    if (!IsInitialEventsEnd(resource))
                    {
                        continue;
                    }

                    var resourceVersion = resource.ResourceVersion();
                    if (string.IsNullOrEmpty(resourceVersion))
                    {
                        activity?.SetStatus(ActivityStatusCode.Error, "The initial-events bookmark did not include a resource version.");
                        return false;
                    }

                    await CommitInitialCacheAsync(nextCache, initialItems, resourceVersion, activity).ConfigureAwait(false);
                    initialSyncCompleted();
                    activity?.SetStatus(ActivityStatusCode.Ok);
                    return true;
                }

                // The initial-events phase is a consistent snapshot of ADDED events. Never
                // publish any part of it until the API server's completion bookmark arrives.
                if (eventType != WatchEventType.Added)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, "Unexpected event before the initial-events bookmark.");
                    return false;
                }

                resource.ApiVersion = _groupApiVersionKind.GroupApiVersion;
                resource.Kind = _groupApiVersionKind.Kind;
                initialItems.Add(resource);
                nextCache[NamespacedName.From(resource)] = resource;
            }
        }

        // Older API servers can ignore unknown query parameters and end the watch without
        // the marker. Fall back instead of publishing an incomplete cache.
        activity?.SetStatus(ActivityStatusCode.Error, "The watch ended before the initial-events bookmark.");
        return false;
    }

    private static bool IsInitialEventsEnd(TResource resource)
        => resource.Metadata?.Annotations?.TryGetValue(InitialEventsEndAnnotation, out var value) == true
            && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    private static async IAsyncEnumerable<(WatchEventType EventType, TResource Resource)> ReadWatchEventsAsync(
        HttpContent content,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            // Blank lines are harmless framing noise and can be skipped. A nonblank frame that
            // cannot be parsed is different: silently dropping it would let a later bookmark
            // advance the resource version past an object we never observed.
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            Watcher<KubernetesObject>.WatchEvent? genericEvent;
            try
            {
                genericEvent = KubernetesJson.Deserialize<Watcher<KubernetesObject>.WatchEvent>(line);
            }
            catch (JsonException error)
            {
                throw new MalformedWatchEventException("The watch stream contained an unparseable event.", error);
            }

            if (genericEvent?.Object is not { } genericObject)
            {
                throw new MalformedWatchEventException("The watch stream contained an event without an object.");
            }

            if (genericObject.Kind == "Status")
            {
                var statusEvent = KubernetesJson.Deserialize<Watcher<V1Status>.WatchEvent>(line);
                if (statusEvent?.Object is not { } status)
                {
                    throw new MalformedWatchEventException("The watch stream contained an incomplete status event.");
                }

                throw new KubernetesException(status);
            }

            Watcher<TResource>.WatchEvent? watchEvent;
            try
            {
                watchEvent = KubernetesJson.Deserialize<Watcher<TResource>.WatchEvent>(line);
            }
            catch (JsonException error)
            {
                throw new MalformedWatchEventException("The watch stream contained an unparseable resource event.", error);
            }

            if (watchEvent?.Object is not { } resource)
            {
                throw new MalformedWatchEventException("The watch stream contained a resource event without an object.");
            }

            yield return (watchEvent.Type, resource);
        }
    }

    private void LogListWatchFailure(Exception error, TimeSpan retryDelay)
    {
        InformerDiagnostics.RecordException(Activity.Current, error);

        if (IsExpiredResourceVersion(error))
        {
            ExpiredResourceVersionLog(Logger, typeof(TResource).Name, retryDelay, error);
            return;
        }

        var statusCode = GetStatusCode(error);
        var level = GetFailureLogLevel(error, statusCode);
        var log = level == LogLevel.Warning ? ListWatchFailureWarningLog : ListWatchFailureErrorLog;
        log(Logger, typeof(TResource).Name, statusCode, retryDelay, error);
    }

    private static LogLevel GetFailureLogLevel(Exception error, int? statusCode)
    {
        if (statusCode is (int)HttpStatusCode.RequestTimeout or (int)HttpStatusCode.TooManyRequests
            || statusCode >= 500)
        {
            return LogLevel.Warning;
        }

        if (statusCode is >= 400 and < 500)
        {
            return LogLevel.Error;
        }

        return error is IOException or HttpRequestException or OperationCanceledException
            ? LogLevel.Warning
            : LogLevel.Error;
    }

    private static int? GetStatusCode(Exception error)
        => error switch
        {
            HttpOperationException httpException => (int?)httpException.Response?.StatusCode,
            KubernetesException kubernetesException => kubernetesException.Status?.Code,
            HttpRequestException httpRequestException => (int?)httpRequestException.StatusCode,
            _ => null,
        };

    private static bool IsExpiredResourceVersion(Exception exception)
        => exception switch
        {
            HttpOperationException httpException => IsExpiredResourceVersion(httpException),
            KubernetesException kubernetesException => IsExpiredResourceVersion(kubernetesException),
            _ => false,
        };

    private static bool IsExpiredResourceVersion(KubernetesException exception)
        => exception.Status?.Code == (int)HttpStatusCode.Gone
            || string.Equals(exception.Status?.Reason, "Expired", StringComparison.Ordinal);

    private static bool IsExpiredResourceVersion(HttpOperationException exception)
        => exception.Response?.StatusCode == HttpStatusCode.Gone;

    private static bool IsRetryable(HttpOperationException exception)
        => IsRetryableStatusCode((int?)exception.Response?.StatusCode);

    private static bool IsRetryable(KubernetesException exception)
        => IsExpiredResourceVersion(exception) || IsRetryableStatusCode(exception.Status?.Code);

    private static bool IsRetryable(HttpRequestException exception)
        // No status code means a transport-level failure, which is transient. A status code is
        // only retried when the API server explicitly marks it as retryable.
        => exception.StatusCode is not { } statusCode || IsRetryableStatusCode((int)statusCode);

    private static bool IsRetryable(Exception exception)
        => exception switch
        {
            HttpOperationException httpException => IsRetryable(httpException),
            KubernetesException kubernetesException => IsRetryable(kubernetesException),
            HttpRequestException httpException => IsRetryable(httpException),
            _ => true,
        };

    private static bool IsRetryableStatusCode(int? statusCode)
        => statusCode is (int)HttpStatusCode.Gone or (int)HttpStatusCode.RequestTimeout
            or (int)HttpStatusCode.TooManyRequests
            || statusCode >= 500;

    // Only these failures are treated as transient by the list/watch loop. Everything else
    // (null references, argument errors, invalid operations, ...) is a defect or a permanent
    // configuration problem and must fault the run instead of being retried indefinitely.
    private static bool IsTransientForRetry(Exception error)
        => error is IOException or SocketException or HttpRequestException or HttpOperationException
            or KubernetesException or TimeoutException;

    private string? GetListResourceVersion()
    {
        lock (_sync)
        {
            if (_lastResourceVersionUnavailable)
            {
                return null;
            }

            // Match client-go: start at the watch cache, then relist from the last observed version.
            return string.IsNullOrEmpty(_lastResourceVersion) ? "0" : _lastResourceVersion;
        }
    }

    private void MarkListResourceVersionUnavailable()
    {
        lock (_sync)
        {
            _lastResourceVersionUnavailable = true;
        }
    }

    private static TimeSpan GetRetryDelay(Exception exception, int attempt, TimeProvider timeProvider)
    {
        const double initialSeconds = 1;
        const double maximumBackoffSeconds = 60;
        const double maximumRetryAfterSeconds = 300;

        var backoffSeconds = Math.Min(initialSeconds * Math.Pow(2, Math.Min(attempt, 6)), maximumBackoffSeconds);
        var jitteredBackoff = TimeSpan.FromSeconds(backoffSeconds * (0.5 + Random.Shared.NextDouble()));
        var retryAfter = GetRetryAfter(exception, timeProvider);

        if (retryAfter is null || retryAfter <= jitteredBackoff)
        {
            return jitteredBackoff;
        }

        return retryAfter.Value > TimeSpan.FromSeconds(maximumRetryAfterSeconds)
            ? TimeSpan.FromSeconds(maximumRetryAfterSeconds)
            : retryAfter.Value;
    }

    private static TimeSpan? GetRetryAfter(Exception exception, TimeProvider timeProvider)
    {
        if (exception is KubernetesException kubernetesException
            && kubernetesException.Status?.Details?.RetryAfterSeconds is { } retryAfterSeconds
            && retryAfterSeconds >= 0)
        {
            return TimeSpan.FromSeconds(retryAfterSeconds);
        }

        if (exception is not HttpOperationException httpOperationException
            || httpOperationException.Response?.Headers is not { } headers
            || !headers.TryGetValue("Retry-After", out var values))
        {
            return null;
        }

        var value = values.FirstOrDefault();
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var retryAt))
        {
            var delay = retryAt - timeProvider.GetUtcNow();
            return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        }

        return null;
    }

    private async Task WaitBeforeRetryAsync(Exception exception, int attempt, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var retryDelay = GetRetryDelay(exception, attempt, _timeProvider);
        LogListWatchFailure(exception, retryDelay);
        await Task.Delay(retryDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
    }

    private Task<HttpOperationResponse<TResponse>> CreateResponseAsync<TResponse>(bool? watch, int? limit, bool? allowWatchBookmarks, string? continueParameter, string? resourceVersion, CancellationToken cancellationToken)
        where TResponse : class
    {
        if (string.IsNullOrEmpty(Namespace))
        {
            return Client.CustomObjects.ListClusterCustomObjectWithHttpMessagesAsync<TResponse>(
                _groupApiVersionKind.Group,
                _groupApiVersionKind.ApiVersion,
                _groupApiVersionKind.PluralName,
                allowWatchBookmarks: allowWatchBookmarks,
                continueParameter: continueParameter,
                fieldSelector: _selector?.FieldSelector,
                watch: watch,
                limit: limit,
                resourceVersion: resourceVersion,
                timeoutSeconds: _timeoutSeconds,
                cancellationToken: cancellationToken);
        }

        return Client.CustomObjects.ListNamespacedCustomObjectWithHttpMessagesAsync<TResponse>(
            _groupApiVersionKind.Group,
            _groupApiVersionKind.ApiVersion,
            Namespace,
            _groupApiVersionKind.PluralName,
            allowWatchBookmarks: allowWatchBookmarks,
            continueParameter: continueParameter,
            fieldSelector: _selector?.FieldSelector,
            watch: watch,
            limit: limit,
            resourceVersion: resourceVersion,
            timeoutSeconds: _timeoutSeconds,
                cancellationToken: cancellationToken);
    }

    private async Task<HttpOperationResponse<TResource>?> CreateWatchListResponseAsync(CancellationToken cancellationToken)
    {
        // KubernetesClient's generic custom-object methods don't expose sendInitialEvents.
        // Use its configured transport and credentials for this one request; other IKubernetes
        // implementations retain the portable list-then-watch behavior.
        if (Client is not Kubernetes kubernetes)
        {
            return null;
        }

        var path = new StringBuilder();
        if (string.IsNullOrEmpty(_groupApiVersionKind.Group))
        {
            path.Append("api/");
        }
        else
        {
            path.Append("apis/")
                .Append(Uri.EscapeDataString(_groupApiVersionKind.Group))
                .Append('/');
        }

        path.Append(Uri.EscapeDataString(_groupApiVersionKind.ApiVersion));
        if (!string.IsNullOrEmpty(Namespace))
        {
            path.Append("/namespaces/").Append(Uri.EscapeDataString(Namespace));
        }

        path.Append('/').Append(Uri.EscapeDataString(_groupApiVersionKind.PluralName));

        var query = new List<string>
        {
            "watch=true",
            "sendInitialEvents=true",
            "allowWatchBookmarks=true",
            "resourceVersionMatch=NotOlderThan",
            $"timeoutSeconds={GetWatchListBootstrapTimeoutSeconds()}",
        };

        if (_selector?.FieldSelector is { } fieldSelector)
        {
            query.Add($"fieldSelector={Uri.EscapeDataString(fieldSelector)}");
        }

        if (Client.BaseUri is null)
        {
            throw new InvalidOperationException("The Kubernetes client has no BaseUri for direct watch requests.");
        }

        var baseUri = Client.BaseUri.ToString().TrimEnd('/') + "/";
        var requestUri = new Uri(new Uri(baseUri, UriKind.Absolute), $"{path}?{string.Join('&', query)}");
        var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Accept.ParseAdd("application/json");
        HttpResponseMessage? response = null;

        try
        {
            if (kubernetes.Credentials is { } credentials)
            {
                await credentials.ProcessHttpRequestAsync(request, cancellationToken).ConfigureAwait(false);
            }

            var httpClient = kubernetes.HttpClient
                ?? throw new ObjectDisposedException(nameof(IKubernetes), "The Kubernetes client has been disposed; direct watch requests are unavailable.");
            response = await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (IsWatchListUnsupported(response.StatusCode, responseBody))
                {
                    throw new WatchListUnsupportedException();
                }

                // The response body is deliberately excluded: it can contain raw resource data
                // and would be copied into logs and telemetry by the failure classifier.
                throw new HttpRequestException(
                    $"WatchList request failed with status {(int)response.StatusCode} ({response.StatusCode}).",
                    inner: null,
                    response.StatusCode);
            }

            return new HttpOperationResponse<TResource>
            {
                Request = request,
                Response = response,
            };
        }
        catch
        {
            response?.Dispose();
            request.Dispose();
            throw;
        }
    }

    // WatchList is an optional API optimization. A server that predates it, has the feature
    // gate disabled, or sits behind a proxy that does not route the query answers 404/405/501.
    // Those responses mean "unsupported", not "the resource is unavailable".
    private static bool IsWatchListUnsupported(HttpStatusCode statusCode, string responseBody)
        => statusCode is HttpStatusCode.NotFound
            or HttpStatusCode.MethodNotAllowed
            or HttpStatusCode.NotImplemented
            || (statusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
                && responseBody.Contains("sendInitialEvents", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Sends a watch request through KubernetesClient's configured transport instead of using
    /// WatcherExt. Its AttachCancellationToken uses a cancellable ContinueWith that abandons the
    /// pending read, leaving an unobserved exception when the stream is later aborted.
    /// </summary>
    private async Task<HttpResponseMessage> CreateWatchResponseAsync(CancellationToken cancellationToken)
    {
        if (Client is not Kubernetes kubernetes)
        {
            throw new InvalidOperationException("A Kubernetes client is required for direct watch requests.");
        }

        var path = new StringBuilder();
        if (string.IsNullOrEmpty(_groupApiVersionKind.Group))
        {
            path.Append("api/");
        }
        else
        {
            path.Append("apis/")
                .Append(Uri.EscapeDataString(_groupApiVersionKind.Group))
                .Append('/');
        }

        path.Append(Uri.EscapeDataString(_groupApiVersionKind.ApiVersion));
        if (!string.IsNullOrEmpty(Namespace))
        {
            path.Append("/namespaces/").Append(Uri.EscapeDataString(Namespace));
        }

        path.Append('/').Append(Uri.EscapeDataString(_groupApiVersionKind.PluralName));

        var query = new List<string>
        {
            "watch=true",
            "allowWatchBookmarks=true",
            $"resourceVersion={Uri.EscapeDataString(_lastResourceVersion ?? string.Empty)}",
        };
        if (_timeoutSeconds is > 0)
        {
            query.Add($"timeoutSeconds={_timeoutSeconds.Value}");
        }

        if (_selector?.FieldSelector is { } fieldSelector)
        {
            query.Add($"fieldSelector={Uri.EscapeDataString(fieldSelector)}");
        }

        if (Client.BaseUri is null)
        {
            throw new InvalidOperationException("The Kubernetes client has no BaseUri for direct watch requests.");
        }

        var baseUri = Client.BaseUri.ToString().TrimEnd('/') + "/";
        var requestUri = new Uri(new Uri(baseUri, UriKind.Absolute), $"{path}?{string.Join('&', query)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Accept.ParseAdd("application/json");

        if (kubernetes.Credentials is { } credentials)
        {
            await credentials.ProcessHttpRequestAsync(request, cancellationToken).ConfigureAwait(false);
        }

        // Kubernetes.Dispose() clears HttpClient. Capture it once so disposal between the
        // check and the send cannot produce a NullReferenceException.
        var httpClient = kubernetes.HttpClient;
        if (httpClient is null)
        {
            throw new ObjectDisposedException(nameof(IKubernetes), "The Kubernetes client has been disposed; direct watch requests are unavailable.");
        }

        try
        {
            return await httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested
            && exception is ObjectDisposedException or HttpRequestException)
        {
            // A host that disposes the client during shutdown can make the send fail with a
            // disposal error. Report cancellation so the informer stops cleanly.
            throw new OperationCanceledException(
                "The Kubernetes client was disposed while the watch was shutting down.",
                exception,
                cancellationToken);
        }
    }

    private sealed class WatchListUnsupportedException : Exception
    {
    }

    // A nonblank, unparseable frame is a recovery boundary: continuing past it would let a
    // later bookmark advance the resource version and lose the object it represented.
    // Deriving from IOException keeps the existing transient-retry classification.
    private sealed class MalformedWatchEventException : IOException
    {
        public MalformedWatchEventException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }
    }

    private async Task ListAsync(CancellationToken cancellationToken)
    {
        using var activity = InformerDiagnostics.ActivitySource.StartActivity(nameof(ListAsync), ActivityKind.Client);
        SetResourceTags(activity);
        activity?.SetTag("k8s.informer.resource_version", _lastResourceVersion);

        var nextCache = new Dictionary<NamespacedName, TResource>();
        var listedItems = new List<TResource>();
        var listResourceVersion = GetListResourceVersion();
        string? nextResourceVersion = null;

        if (_selector?.FieldSelector is not null)
        {
            SynchronizeStartedWithSelectorLog(Logger, typeof(TResource).Name, _selector.FieldSelector, null);
        }
        else
        {
            SynchronizeStartedLog(Logger, typeof(TResource).Name, null);
        }

        string? continueParameter = null;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();

            // request next page of items
            using var listWithHttpMessage = await CreateListResponseAsync(
                continueParameter,
                string.IsNullOrEmpty(continueParameter) ? listResourceVersion : null,
                cancellationToken).ConfigureAwait(false);

            var list = listWithHttpMessage.Body;
            foreach (var item in list.Items)
            {
                // These properties are not already set on items while listing
                // assigned here for consistency
                item.ApiVersion = _groupApiVersionKind.GroupApiVersion;
                item.Kind = _groupApiVersionKind.Kind;

                var key = NamespacedName.From(item);
                nextCache[key] = item;
                listedItems.Add(item);
            }

            // keep track of values needed for next page and to start watching
            nextResourceVersion = list.ResourceVersion();
            continueParameter = list.Continue();
        }
        while (!string.IsNullOrEmpty(continueParameter));

        await CommitInitialCacheAsync(nextCache, listedItems, nextResourceVersion, activity).ConfigureAwait(false);

        SynchronizeCompleteLog(Logger, typeof(TResource).Name, null);
        activity?.SetStatus(ActivityStatusCode.Ok);
        activity?.SetTag("k8s.informer.resource_count", nextCache.Count);
    }

    private async Task CommitInitialCacheAsync(
        Dictionary<NamespacedName, TResource> nextCache,
        IReadOnlyList<TResource> initialItems,
        string? resourceVersion,
        Activity? activity)
    {
        ImmutableList<Registration> registrations;
        List<Task> deliveryTasks = [];
        lock (_sync)
        {
            var previousCache = _cache;
            _cache = nextCache;
            _lastResourceVersion = resourceVersion;
            _lastResourceVersionUnavailable = false;
            _initialListCompleted = true;
            registrations = _registrations;

            foreach (var item in initialItems)
            {
                var key = NamespacedName.From(item);
                // Existing cache entries are surfaced as modifications during a resync.
                if (previousCache.TryGetValue(key, out var previousItem)
                    && previousItem.ResourceVersion() is { Length: > 0 } previousResourceVersion
                    && item.ResourceVersion() == previousResourceVersion)
                {
                    continue;
                }

                var eventType = previousCache.ContainsKey(key)
                    ? WatchEventType.Modified
                    : WatchEventType.Added;
                EnqueueInitialCallbacks(registrations, eventType, item);
            }

            foreach (var (key, item) in previousCache)
            {
                if (nextCache.ContainsKey(key))
                {
                    continue;
                }

                // Reuse the last-known object so delete handlers retain the resource's full state.
                EnqueueInitialCallbacks(registrations, WatchEventType.Deleted, item);
            }

            foreach (var registration in registrations)
            {
                deliveryTasks.Add(registration.EnqueueReady());
            }
        }

        await Task.WhenAll(deliveryTasks).ConfigureAwait(false);
        activity?.SetTag("k8s.informer.resource_count", nextCache.Count);
    }

    private async Task<HttpOperationResponse<KubernetesList<TResource>>> CreateListResponseAsync(
        string? continueParameter,
        string? resourceVersion,
        CancellationToken cancellationToken)
    {
        try
        {
            return await CreateResponseAsync<KubernetesList<TResource>>(
                watch: null,
                limit: _resourceListLimit,
                allowWatchBookmarks: null,
                continueParameter: continueParameter,
                resourceVersion: resourceVersion,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (HttpOperationException exception) when (IsExpiredResourceVersion(exception))
        {
            MarkListResourceVersionUnavailable();
            throw;
        }
        catch (KubernetesException exception) when (IsExpiredResourceVersion(exception))
        {
            MarkListResourceVersionUnavailable();
            throw;
        }
    }

    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        using var activity = InformerDiagnostics.ActivitySource.StartActivity(nameof(WatchAsync), ActivityKind.Client);
        SetResourceTags(activity);
        activity?.SetTag("k8s.informer.resource_version", _lastResourceVersion);

        WatchingResourceLog(Logger, typeof(TResource).Name, _lastResourceVersion, null);

        // The idle timestamp is read by the timer callback and written by the event loop.
        // Use interlocked access on tick counts (stored in an array so ref access is safe in a
        // captured local) instead of a shared DateTimeOffset, whose struct write can tear.
        var lastEventTicks = new long[1];
        lastEventTicks[0] = _timeProvider.GetUtcNow().UtcTicks;
        using var reconnectCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var checkLastEventUtcTimer = _timeProvider.CreateTimer(_ =>
        {
            var elapsedTicks = _timeProvider.GetUtcNow().UtcTicks - Volatile.Read(ref lastEventTicks[0]);
            if (elapsedTicks > IdleWatchReconnectTicks)
            {
                Interlocked.Exchange(ref lastEventTicks[0], long.MaxValue);
                DisposingWatcherLog(Logger, typeof(TResource).Name, null);
                reconnectCancellationTokenSource.Cancel();
            }
        }, state: null, dueTime: TimeSpan.FromSeconds(45), period: TimeSpan.FromSeconds(45));

        async Task ConsumeEventsAsync(HttpContent content, CancellationToken watchToken)
        {
            await foreach (var (eventType, resource) in ReadWatchEventsAsync(content, watchToken).ConfigureAwait(true))
            {
                Interlocked.Exchange(ref lastEventTicks[0], _timeProvider.GetUtcNow().UtcTicks);
                OnEvent(eventType, resource);
            }
        }

        try
        {
            if (Client is Kubernetes)
            {
                // Read the response ourselves so the token is observed by the awaited read.
                using var response = await CreateWatchResponseAsync(reconnectCancellationTokenSource.Token).ConfigureAwait(true);
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(reconnectCancellationTokenSource.Token).ConfigureAwait(false);
                    throw new HttpOperationException($"Watch request failed with status {(int)response.StatusCode} ({response.StatusCode})")
                    {
                        Response = new HttpResponseMessageWrapper(response, body),
                    };
                }

                await ConsumeEventsAsync(response.Content, reconnectCancellationTokenSource.Token).ConfigureAwait(true);
            }
            else
            {
                // Portable fallback for custom IKubernetes implementations: the generated
                // client returns a streaming watch response consumed by the same reader.
                using var envelope = await CreatePortableWatchResponseAsync(reconnectCancellationTokenSource.Token).ConfigureAwait(true);
                await ConsumeEventsAsync(envelope.Response.Content, reconnectCancellationTokenSource.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (reconnectCancellationTokenSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
        }
    }

    private Task<HttpOperationResponse<TResource>> CreatePortableWatchResponseAsync(CancellationToken cancellationToken)
        => CreateResponseAsync<TResource>(
            watch: true,
            limit: null,
            allowWatchBookmarks: true,
            continueParameter: null,
            resourceVersion: _lastResourceVersion,
            cancellationToken: cancellationToken);

    private void OnEvent(WatchEventType watchEventType, TResource item)
    {
        using var activity = InformerDiagnostics.ActivitySource.StartActivity(nameof(OnEvent), ActivityKind.Internal);
        SetResourceTags(activity);
        activity?.SetTag("k8s.informer.event_type", watchEventType.ToString());
        activity?.SetTag("k8s.resource.name", item.Name());
        activity?.SetTag("k8s.resource.namespace", item.Namespace());
        activity?.SetTag("k8s.resource.version", item.ResourceVersion());

        InformerWatchEventLog(
            Logger,
            typeof(TResource).Name,
            watchEventType,
            item.Kind,
            item.Name(),
            item.Namespace(),
            item.ResourceVersion(),
            null);

        ImmutableList<Registration> registrations;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            if (watchEventType == WatchEventType.Added ||
                watchEventType == WatchEventType.Modified)
            {
                // BUGBUG: log warning if cache was not in expected state
                _cache[NamespacedName.From(item)] = item;
            }

            if (watchEventType == WatchEventType.Deleted)
            {
                _cache.Remove(NamespacedName.From(item));
            }

            if (watchEventType == WatchEventType.Added ||
                watchEventType == WatchEventType.Modified ||
                watchEventType == WatchEventType.Deleted ||
                watchEventType == WatchEventType.Bookmark)
            {
                _lastResourceVersion = item.ResourceVersion();
            }

            registrations = _registrations;

            if (watchEventType == WatchEventType.Added ||
                watchEventType == WatchEventType.Modified ||
                watchEventType == WatchEventType.Deleted)
            {
                EnqueueRegistrationCallbacks(registrations, watchEventType, item);
            }
        }
    }

    private void SetResourceTags(Activity? activity)
    {
        activity?.SetTag("k8s.resource.type", typeof(TResource).Name);
        activity?.SetTag("k8s.group", _groupApiVersionKind.Group);
        activity?.SetTag("k8s.version", _groupApiVersionKind.ApiVersion);
        activity?.SetTag("k8s.resource.kind", _groupApiVersionKind.Kind);
        activity?.SetTag("k8s.resource.plural", _groupApiVersionKind.PluralName);
        activity?.SetTag("k8s.namespace.name", Namespace);
    }

    private static void EnqueueInitialCallbacks(ImmutableList<Registration> registrations, WatchEventType eventType, TResource resource)
    {
        if (registrations.IsEmpty)
        {
            return;
        }

        var serializedResource = KubernetesJson.Serialize(resource);
        foreach (var registration in registrations)
        {
            registration.EnqueueInitial(
                eventType,
                KubernetesJson.Deserialize<TResource>(serializedResource));
        }
    }

    private static void EnqueueRegistrationCallbacks(ImmutableList<Registration> registrations, WatchEventType eventType, TResource resource)
    {
        if (registrations.IsEmpty)
        {
            return;
        }

        var serializedResource = KubernetesJson.Serialize(resource);
        foreach (var registration in registrations)
        {
            registration.Enqueue(
                eventType,
                KubernetesJson.Deserialize<TResource>(serializedResource));
        }
    }

    private static TResource CloneResource(TResource resource)
        => KubernetesJson.Deserialize<TResource>(KubernetesJson.Serialize(resource));

    private void ReportCallbackFailure(Exception error)
        => CallbackFailedLog(Logger, typeof(TResource).Name, error);

    private void ReportRegistrationBacklog()
        => RegistrationBacklogLog(Logger, typeof(TResource).Name, Registration.MaxQueuedNotifications, null);
}








