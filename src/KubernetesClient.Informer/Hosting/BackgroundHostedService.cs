// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace KubernetesClient.Informer.Hosting;

/// <summary>
/// Class BackgroundHostedService.
/// Implements the <see cref="IHostedService" />
/// Implements the <see cref="IDisposable" />.
/// </summary>
/// <seealso cref="IHostedService" />
/// <seealso cref="IDisposable" />
public abstract class BackgroundHostedService : IHostedService, IDisposable
{
    private static readonly Action<ILogger, string, Exception?> RunStartingLog = LoggerMessage.Define<string>(
        LogLevel.Information,
        new EventId(1, "RunStarting"),
        "Calling RunAsync for {BackgroundHostedService}");
    private static readonly Action<ILogger, string, Exception?> RunCompleteLog = LoggerMessage.Define<string>(
        LogLevel.Information,
        new EventId(2, "RunComplete"),
        "RunAsync completed for {BackgroundHostedService}");
    private static readonly Action<ILogger, string, Exception?> RequestedStopApplicationLog = LoggerMessage.Define<string>(
        LogLevel.Information,
        new EventId(3, "RequestedStopApplication"),
        "Called StopApplication for {BackgroundHostedService}");

    private readonly IHostApplicationLifetime _hostApplicationLifetime;
    private readonly CancellationTokenRegistration _hostApplicationStoppingRegistration;
    private readonly CancellationTokenSource _runCancellation = new CancellationTokenSource();
    private readonly string _serviceTypeName;
    private bool _disposedValue;
    private Task? _runTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="BackgroundHostedService"/> class.
    /// </summary>
    /// <param name="hostApplicationLifetime">The host application lifetime.</param>
    /// <param name="logger">The logger.</param>
    protected BackgroundHostedService(
        IHostApplicationLifetime hostApplicationLifetime,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(hostApplicationLifetime);
        ArgumentNullException.ThrowIfNull(logger);
        _hostApplicationLifetime = hostApplicationLifetime;
        Logger = logger;

        // register the stoppingToken to become cancelled as soon as the
        // shutdown sequence is initiated.
        _hostApplicationStoppingRegistration = _hostApplicationLifetime.ApplicationStopping.Register(_runCancellation.Cancel);

        var serviceType = GetType();
        if (serviceType.IsGenericType)
        {
            _serviceTypeName = $"{serviceType.Name.Split('`').First()}<{string.Join(",", serviceType.GenericTypeArguments.Select(type => type.Name))}>";
        }
        else
        {
            _serviceTypeName = serviceType.Name;
        }
    }

    /// <summary>
    /// Gets or sets the logger.
    /// </summary>
    /// <value>The logger.</value>
    protected ILogger Logger { get; set; }

    /// <summary>
    /// Gets the token that is canceled when the host stops or the service is disposed.
    /// </summary>
    protected CancellationToken RunCancellationToken => _runCancellation.Token;

    /// <summary>
    /// Triggered when the application host is ready to start the service.
    /// </summary>
    /// <param name="cancellationToken">Indicates that the start process has been aborted.</param>
    /// <returns>Task.</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // fork off a new async causality line beginning with the call to RunAsync
        _runTask = Task.Run(CallRunAsync, CancellationToken.None);

        // the rest of the startup sequence should proceed without delay
        return Task.CompletedTask;

        // entry-point to run async background work separated from the startup sequence
        async Task CallRunAsync()
        {
            // don't bother running in case of abnormally early shutdown
            _runCancellation.Token.ThrowIfCancellationRequested();

            try
            {
                RunStartingLog(Logger, _serviceTypeName, null);

                try
                {
                    // call the overridden method
                    await RunAsync(_runCancellation.Token).ConfigureAwait(false);
                }
                finally
                {
                    RunCompleteLog(Logger, _serviceTypeName, null);
                }
            }
            catch
            {
                if (!_hostApplicationLifetime.ApplicationStopping.IsCancellationRequested)
                {
                    // For any exception the application is instructed to tear down.
                    // this would normally happen if IHostedService.StartAsync throws, so it
                    // is a safe assumption the intent of an unhandled exception from background
                    // RunAsync is the same.
                    _hostApplicationLifetime.StopApplication();

                    RequestedStopApplicationLog(Logger, _serviceTypeName, null);
                }

                throw;
            }
        }
    }

    /// <summary>
    /// stop as an asynchronous operation.
    /// </summary>
    /// <param name="cancellationToken">Indicates that the shutdown process should no longer be graceful.</param>
    /// <returns>A <see cref="Task" /> representing the result of the asynchronous operation.</returns>
    public virtual async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            // signal for the RunAsync call to be completed
            _runCancellation.Cancel();

            // Join the run task when it completes, but respect the host's shutdown deadline.
            // Exceptions from a completed run task still propagate through Hosting.
            if (_runTask is not null)
            {
                await _runTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // this exception is ignored - it's a natural result of cancellation token
        }
        finally
        {
            if (_runTask?.IsCompleted == true)
            {
                _runTask = null;
            }
        }
    }

    /// <summary>
    /// Runs the asynchronous background work.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token that can be used by other objects or threads to receive notice of cancellation.</param>
    /// <returns>A <see cref="Task" /> representing the result of the asynchronous operation.</returns>
    public abstract Task RunAsync(CancellationToken cancellationToken);

    /// <summary>Releases the resources used by this service.</summary>
    /// <param name="disposing"><see langword="true"/> to release managed and unmanaged resources; otherwise, <see langword="false"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!_disposedValue)
        {
            if (disposing)
            {
                try
                {
                    _runCancellation.Cancel();
                    _runCancellation.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // ignore redundant exception to allow shutdown sequence to progress uninterrupted
                }

                try
                {
                    _hostApplicationStoppingRegistration.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    // ignore redundant exception to allow shutdown sequence to progress uninterrupted
                }
            }

            _disposedValue = true;
        }
    }

    /// <summary>Releases all resources used by this service.</summary>
    public void Dispose()
    {
        // Do not change this code. Put cleanup code in 'Dispose(bool disposing)' method
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }
}
