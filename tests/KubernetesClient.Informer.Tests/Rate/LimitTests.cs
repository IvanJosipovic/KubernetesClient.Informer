// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using Xunit;

namespace KubernetesClient.Informer.Rate.Tests;

public class LimitTests
{
    [Theory]
    [InlineData(15, 1, 15)]
    [InlineData(15, 120, 1800)]
    [InlineData(15, .1, 1.5)]
    [InlineData(300, 2, 600)]
    public void TokensFromDuration(double perSecond, double durationSeconds, double tokens)
    {
        var limit = new Limit(perSecond);

        var tokensFromDuration = limit.TokensFromDuration(TimeSpan.FromSeconds(durationSeconds));

        Assert.Equal(tokens, tokensFromDuration);
    }

    [Theory]
    [InlineData(15, 1, 15)]
    [InlineData(15, 120, 1800)]
    [InlineData(15, .1, 1.5)]
    [InlineData(300, 2, 600)]
    public void DurationFromTokens(double perSecond, double durationSeconds, double tokens)
    {
        var limit = new Limit(perSecond);

        var durationFromTokens = limit.DurationFromTokens(tokens);

        Assert.Equal(TimeSpan.FromSeconds(durationSeconds), durationFromTokens);
    }

    [Fact]
    public void EqualityHashCodeAndOperatorsUseTheRate()
    {
        var first = new Limit(10);
        var same = new Limit(10);
        var different = new Limit(20);

        Assert.True(first == same);
        Assert.False(first != same);
        Assert.True(first.Equals((object)same));
        Assert.False(first.Equals(new object()));
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(first, different);
    }

    [Fact]
    public void MaxAndZeroLimitsConvertDurationsConsistently()
    {
        Assert.Equal(0, new Limit(0).TokensFromDuration(TimeSpan.FromDays(1)));
        Assert.Equal(double.PositiveInfinity, Limit.Max.TokensFromDuration(TimeSpan.FromSeconds(2)));
        Assert.Equal(TimeSpan.Zero, Limit.Max.DurationFromTokens(10));
    }
}
