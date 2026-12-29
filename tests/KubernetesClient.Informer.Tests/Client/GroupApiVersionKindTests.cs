// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using k8s.Models;
using Xunit;

namespace KubernetesClient.Informer.Client.Tests;

public class GroupApiVersionKindTests
{
    [Fact]
    public void ConstructorBuildsCoreAndGroupedApiVersions()
    {
        var core = new GroupApiVersionKind("", "v1", "Pod", "pods");
        var grouped = new GroupApiVersionKind("apps", "v1", "Deployment", "deployments");

        Assert.Empty(core.Group);
        Assert.Equal("v1", core.GroupApiVersion);
        Assert.Equal("apps/v1", grouped.GroupApiVersion);
        Assert.Equal("Deployment", grouped.Kind);
        Assert.Equal("deployments", grouped.PluralName);
        Assert.Equal("Pod.v1", core.ToString());
        Assert.Equal("Deployment.apps/v1", grouped.ToString());
    }

    [Fact]
    public void FromKubernetesTypeUsesEntityMetadata()
    {
        var metadata = GroupApiVersionKind.From<V1Pod>();

        Assert.Empty(metadata.Group);
        Assert.Equal("v1", metadata.ApiVersion);
        Assert.Equal("Pod", metadata.Kind);
        Assert.Equal("pods", metadata.PluralName);
    }

    [Fact]
    public void FromRejectsNullOrNonKubernetesTypes()
    {
        Assert.Throws<ArgumentNullException>(() => GroupApiVersionKind.From(null!));
#pragma warning disable CA2263
        Assert.Throws<ArgumentException>(() => GroupApiVersionKind.From(typeof(object)));
#pragma warning restore CA2263
    }

    [Fact]
    public void EqualityUsesGroupVersionKindIdentity()
    {
        var first = new GroupApiVersionKind("example.com", "v1", "Widget", "widgets");
        var same = new GroupApiVersionKind("example.com", "v1", "Widget", "widgets");
        var differentPlural = new GroupApiVersionKind("example.com", "v1", "Widget", "legacywidgets");

        Assert.True(first.Equals(same));
        Assert.True(first == same);
        Assert.False(first != same);
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.Equal(first, differentPlural);
        Assert.Equal(first.GetHashCode(), differentPlural.GetHashCode());
        Assert.True(first.Equals((object)same));
        Assert.False(first.Equals(new object()));
    }
}
