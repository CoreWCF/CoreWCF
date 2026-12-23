// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreWCF.Channels;
using Xunit;

namespace CoreWCF.Primitives.Tests.Runtime
{
    public class IOThreadTimerTests
    {
        private static readonly Assembly s_primitivesAssembly = typeof(BufferManager).Assembly;
        private static readonly Type s_waitableTimerType =
            s_primitivesAssembly.GetType("CoreWCF.Runtime.IOThreadTimer+WaitableTimer", throwOnError: true);

        [Fact]
        public async Task WaitAnySupportsDueTimeBeyondMaxWaitHandleTimeout()
        {
            // The wait has to be longer than int.MaxValue milliseconds (about 24.86 days)
            long dueTime = GetTicksNow() + TimeSpan.FromDays(30).Ticks;
            using EventWaitHandle first = CreateWaitableTimer(dueTime);
            using EventWaitHandle second = CreateWaitableTimer(dueTime);
            Array waitableTimers = Array.CreateInstance(s_waitableTimerType, 2);
            waitableTimers.SetValue(first, 0);
            waitableTimers.SetValue(second, 1);
            MethodInfo waitAny = s_waitableTimerType.GetMethod("WaitAny", new[] { waitableTimers.GetType() });

            Task<int> waitTask = Task.Factory.StartNew(
                () => (int)waitAny.Invoke(null, new object[] { waitableTimers }),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);

            Task completedTask = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromMilliseconds(500)));
            if (completedTask == waitTask)
            {
                await waitTask; // Surfaces the exception if the wait failed
            }

            Assert.NotSame(waitTask, completedTask);

            // Bringing the due time forward has to wake up the waiter
            SetDueTime(first, GetTicksNow());
            completedTask = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.Same(waitTask, completedTask);
            Assert.Equal(0, await waitTask);
        }

        private static EventWaitHandle CreateWaitableTimer(long dueTime)
        {
            var waitableTimer = (EventWaitHandle)Activator.CreateInstance(s_waitableTimerType);
            SetDueTime(waitableTimer, dueTime);
            return waitableTimer;
        }

        private static void SetDueTime(EventWaitHandle waitableTimer, long dueTime)
        {
            s_waitableTimerType.GetMethod("Set", new[] { typeof(long) }).Invoke(waitableTimer, new object[] { dueTime });
        }

        private static long GetTicksNow()
        {
            Type ticksType = s_primitivesAssembly.GetType("CoreWCF.Runtime.Ticks", throwOnError: true);
            return (long)ticksType.GetProperty("Now", BindingFlags.Public | BindingFlags.Static).GetValue(null);
        }
    }
}
