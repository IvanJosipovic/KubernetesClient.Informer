// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using k8s;
using k8s.Models;
using KubernetesClient.Informer.Client;
using KubernetesClient.Informer.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace KubernetesClient.Informer.Hosting.Tests;

public class ServiceCollectionHostedServiceAdapterExtensionsTests
{
    [Fact]
    public async Task HostedServiceAdapterStartsAnInformerByDefault()
    {
        var informer = new Mock<IResourceInformer<V1Pod>>();
        informer.Setup(service => service.StartAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var adapter = new HostedServiceAdapter<IResourceInformer<V1Pod>>(informer.Object);

        await adapter.StartAsync(TestContext.Current.CancellationToken);

        informer.Verify(service => service.StartWatching(), Times.Once);
    }

    [Fact]
    public async Task RegisterHostedServiceStartsAnInformerByDefault()
    {
        var informer = new Mock<IResourceInformer<V1Pod>>();
        informer.Setup(service => service.StartAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        informer.Setup(service => service.StopAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        using var host = new HostBuilder()
            .ConfigureServices((_, services) =>
            {
                services.AddSingleton<IResourceInformer<V1Pod>>(informer.Object);
                services.RegisterHostedService<IResourceInformer<V1Pod>>();
            })
            .Build();

        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);

        informer.Verify(service => service.StartWatching(), Times.Once);
    }

    [Fact]
    public void RegisterHostedServiceIsIdempotent()
    {
        var informer = new Mock<IResourceInformer<V1Pod>>();
        var services = new ServiceCollection();
        services.AddSingleton(informer.Object);

        services.RegisterHostedService<IResourceInformer<V1Pod>>();
        services.RegisterHostedService<IResourceInformer<V1Pod>>();

        using var provider = services.BuildServiceProvider();
        Assert.Single(provider.GetServices<IHostedService>());
    }

    [Fact]
    public async Task AdapterForwardsStartAndStopCalls()
    {
        var startToken = new CancellationTokenSource().Token;
        var stopToken = new CancellationTokenSource().Token;
        var informer = new Mock<IResourceInformer<V1Pod>>();
        informer.Setup(service => service.StartAsync(startToken)).Returns(Task.CompletedTask);
        informer.Setup(service => service.StopAsync(stopToken)).Returns(Task.CompletedTask);
        var adapter = new HostedServiceAdapter<IResourceInformer<V1Pod>>(informer.Object);

        await adapter.StartAsync(startToken);
        await adapter.StopAsync(stopToken);

        informer.Verify(service => service.StartWatching(), Times.Once);
        informer.Verify(service => service.StartAsync(startToken), Times.Once);
        informer.Verify(service => service.StopAsync(stopToken), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CustomResourceInformerRegistrationUsesTheRequestedService(bool useExplicitStartOption)
    {
        var services = new ServiceCollection();
        if (useExplicitStartOption)
        {
            services.RegisterResourceInformer<V1Pod, TestResourceInformer>(startWatchingOnHostStart: false);
        }
        else
        {
            services.RegisterResourceInformer<V1Pod, TestResourceInformer>();
        }

        using var provider = services.BuildServiceProvider();
        var informer = provider.GetRequiredService<IResourceInformer<V1Pod>>();

        Assert.IsType<TestResourceInformer>(informer);
        Assert.Null(informer.Namespace);
        Assert.Single(provider.GetServices<IHostedService>());
    }

    private sealed class TestResourceInformer : IResourceInformer<V1Pod>
    {
        public ResourceInformerStatus Status => ResourceInformerStatus.NotStarted;

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void StartWatching()
        {
        }

        public Task ReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task RunInfinite(CancellationToken cancellationToken) => Task.CompletedTask;

        public IResourceInformerRegistration Register(ResourceInformerCallback<V1Pod> callback)
            => new Mock<IResourceInformerRegistration>().Object;

        public IResourceInformerRegistration Register(
            ResourceInformerCallback<IKubernetesObject<V1ObjectMeta>> callback)
            => new Mock<IResourceInformerRegistration>().Object;
    }
}
