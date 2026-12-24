// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace CoreWCF.Primitives.Tests
{
    // Regression tests for https://github.com/CoreWCF/CoreWCF/issues/1735.
    // The types are internal and this assembly has no InternalsVisibleTo, so they are called through reflection.
    public class TimeoutTokenSourceTests
    {
        private static readonly MethodInfo s_fromTimeout = GetMethod("TimeoutTokenSource", "FromTimeout", typeof(int));
        private static readonly MethodInfo s_getOriginalTimeout = GetMethod("TimeoutHelper", "GetOriginalTimeout", typeof(CancellationToken));

        [Fact]
        public void CallsWithinOneCoalescingWindowShareOneToken()
        {
            var tokens = new HashSet<CancellationToken>();
            for (int i = 0; i < 10000; i++)
            {
                tokens.Add(FromTimeout(TimeSpan.FromMinutes(15)));
            }

            // A 15 min timeout is coalesced into 480 ms windows, so the loop spans only a few of them.
            // Before the fix every call created its own source that lived until the timeout expired.
            Assert.InRange(tokens.Count, 1, 10);
            foreach (CancellationToken token in tokens)
            {
                Assert.Equal(TimeSpan.FromMinutes(15), GetOriginalTimeout(token));
            }
        }

        [Fact]
        public void DifferentTimeoutsInOneWindowKeepTheirOriginalTimeout()
        {
            // Both land in the same coalescing window, but GetOriginalTimeout needs a source per timeout.
            CancellationToken first = FromTimeout(TimeSpan.FromMilliseconds(900000));
            CancellationToken second = FromTimeout(TimeSpan.FromMilliseconds(900001));

            Assert.NotEqual(first, second);
            Assert.Equal(TimeSpan.FromMilliseconds(900000), GetOriginalTimeout(first));
            Assert.Equal(TimeSpan.FromMilliseconds(900001), GetOriginalTimeout(second));
        }

        [Fact]
        public async Task SharedTokenIsCancelledWhenTimeoutExpires()
        {
            CancellationToken token = FromTimeout(TimeSpan.FromMilliseconds(100));
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => cancelled.TrySetResult(true)))
            {
                Task completed = await Task.WhenAny(cancelled.Task, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
                Assert.Same(cancelled.Task, completed);
            }
        }

        private static CancellationToken FromTimeout(TimeSpan timeout)
            => (CancellationToken)s_fromTimeout.Invoke(null, new object[] { (int)timeout.TotalMilliseconds });

        private static TimeSpan GetOriginalTimeout(CancellationToken token)
            => (TimeSpan)s_getOriginalTimeout.Invoke(null, new object[] { token });

        private static MethodInfo GetMethod(string typeName, string methodName, Type parameterType)
            => Type.GetType($"CoreWCF.Runtime.{typeName}, CoreWCF.Primitives", throwOnError: true)
                .GetMethod(methodName, BindingFlags.Public | BindingFlags.Static, null, new[] { parameterType }, null);
    }
}
