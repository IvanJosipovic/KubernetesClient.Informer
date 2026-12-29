// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using k8s;
using k8s.Models;
using System.Threading;
using System.Threading.Channels;

namespace KubernetesClient.Informer.Client;

public partial class ResourceInformer<TResource> where TResource : class, IKubernetesObject<V1ObjectMeta>, new()
{
    internal sealed class Registration : IResourceInformerRegistration
    {
        // A stalled consumer must not grow memory without bound. Only live watch events count
        // toward this limit: the one-shot cache replay (initial sync, relist, or late registration)
        // is bounded by the informer cache itself and must never be truncated, because a silently
        // dropped snapshot event would leave ReadyAsync successful with an incomplete cache.
        internal const int MaxQueuedNotifications = 10_000;

        private readonly Channel<Notification> _notifications = Channel.CreateUnbounded<Notification>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _waitForInformerSync;
        private Task _processingTask = Task.CompletedTask;
        private int _disposedValue;
        private int _queuedCount;

        private readonly record struct Notification(
            WatchEventType? EventType,
            TResource? Resource,
            TaskCompletionSource? DeliveryBarrier,
            bool IsInitial);

        public Registration(ResourceInformer<TResource> resourceInformer, ResourceInformerCallback<TResource> callback, bool waitForInformerSync)
        {
            ResourceInformer = resourceInformer;
            Callback = callback;
            _waitForInformerSync = waitForInformerSync;
        }

        ~Registration()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: false);
        }

        public ResourceInformer<TResource> ResourceInformer { get; }
        public ResourceInformerCallback<TResource> Callback { get; }

        internal void Start()
        {
            _processingTask = Task.Run(ProcessNotificationsAsync);
        }

        internal Task Completion => _processingTask;

        internal void Enqueue(WatchEventType eventType, TResource resource)
        {
            if (Volatile.Read(ref _disposedValue) != 0)
            {
                return;
            }

            if (Interlocked.Increment(ref _queuedCount) > MaxQueuedNotifications)
            {
                Interlocked.Decrement(ref _queuedCount);
                ResourceInformer.ReportRegistrationBacklog();
                Dispose();
                return;
            }

            if (!_notifications.Writer.TryWrite(new Notification(eventType, resource, DeliveryBarrier: null, IsInitial: false)))
            {
                Interlocked.Decrement(ref _queuedCount);
            }
        }

        internal void EnqueueInitial(WatchEventType eventType, TResource resource)
            => _notifications.Writer.TryWrite(new Notification(eventType, resource, DeliveryBarrier: null, IsInitial: true));

        internal Task EnqueueReady()
        {
            var deliveryBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_notifications.Writer.TryWrite(new Notification(
                EventType: null,
                Resource: null,
                deliveryBarrier,
                IsInitial: false)))
            {
                deliveryBarrier.TrySetResult();
            }

            return deliveryBarrier.Task;
        }

        internal void Complete()
        {
            EnqueueReady();
            _notifications.Writer.TryComplete();
        }

        private async Task ProcessNotificationsAsync()
        {
            try
            {
                await foreach (var notification in _notifications.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    if (notification.DeliveryBarrier is { } deliveryBarrier)
                    {
                        _ready.TrySetResult();
                        deliveryBarrier.TrySetResult();
                        continue;
                    }

                    try
                    {
                        Callback.Invoke(notification.EventType!.Value, notification.Resource!);
                    }
                    catch (Exception error)
                    {
                        // Remove the failing callback before logging so a slow logger cannot leave
                        // the failed registration eligible for additional watch notifications.
                        Dispose();
                        ResourceInformer.ReportCallbackFailure(error);
                        _ready.TrySetException(error);
                        while (_notifications.Reader.TryRead(out var remaining))
                        {
                            remaining.DeliveryBarrier?.TrySetResult();
                            if (!remaining.IsInitial && remaining.EventType is not null)
                            {
                                Interlocked.Decrement(ref _queuedCount);
                            }
                        }

                        return;
                    }
                    finally
                    {
                        if (!notification.IsInitial)
                        {
                            Interlocked.Decrement(ref _queuedCount);
                        }
                    }
                }
            }
            catch (Exception error)
            {
                ResourceInformer.ReportCallbackFailure(error);
                _ready.TrySetException(error);
                Dispose();
            }
            finally
            {
                _ready.TrySetResult();
            }
        }

        public async Task ReadyAsync(CancellationToken cancellationToken)
        {
            if (_waitForInformerSync)
            {
                var localReady = _ready.Task.WaitAsync(cancellationToken);
                var informerReady = ResourceInformer.ReadyAsync(cancellationToken);
                var firstCompleted = await Task.WhenAny(localReady, informerReady).ConfigureAwait(false);
                await firstCompleted.ConfigureAwait(false);
                await Task.WhenAll(localReady, informerReady).ConfigureAwait(false);
                return;
            }

            await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposedValue, 1) == 0)
            {
                lock (ResourceInformer._sync)
                {
                    ResourceInformer._registrations = ResourceInformer._registrations.Remove(this);
                    Complete();
                }
            }
        }

        public void Dispose()
        {
            // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
