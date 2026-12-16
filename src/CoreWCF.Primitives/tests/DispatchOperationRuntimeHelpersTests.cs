// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CoreWCF.Dispatcher;
using Xunit;

namespace CoreWCF.Primitives.Tests
{
    public class DispatchOperationRuntimeHelpersTests
    {
        private const int RoundCount = 4;
        private const int ThreadCount = 16;
        private const int RegistrationsPerThread = 32;

        [Fact]
        public void RegisterOperationInvoker_ConcurrentRegistrations_AreAllRecorded()
        {
            IDictionary registry = GetOperationInvokers();
            string prefix = "CoreWCF.Primitives.Tests.ConcurrentRegistration." + Guid.NewGuid().ToString("N");

            for (int round = 0; round < RoundCount; round++)
            {
                string[][] keys = CreateKeys(prefix, round);
                Exception[] errors = new Exception[ThreadCount];
                using Barrier barrier = new(ThreadCount);
                Thread[] threads = new Thread[ThreadCount];
                for (int i = 0; i < ThreadCount; i++)
                {
                    int threadIndex = i;
                    threads[i] = new Thread(() =>
                    {
                        barrier.SignalAndWait();
                        try
                        {
                            IOperationInvoker invoker = new NoOpOperationInvoker();
                            foreach (string key in keys[threadIndex])
                            {
                                DispatchOperationRuntimeHelpers.RegisterOperationInvoker(key, invoker);
                            }
                        }
                        catch (Exception ex)
                        {
                            errors[threadIndex] = ex;
                        }
                    })
                    {
                        IsBackground = true
                    };
                    threads[i].Start();
                }

                foreach (Thread thread in threads)
                {
                    Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "Registration thread did not complete in time.");
                }

                for (int i = 0; i < ThreadCount; i++)
                {
                    Assert.Null(errors[i]);
                }

                for (int i = 0; i < ThreadCount; i++)
                {
                    foreach (string key in keys[i])
                    {
                        Assert.True(registry.Contains(key), $"Registration for '{key}' was lost.");
                    }
                }
            }
        }

        private static string[][] CreateKeys(string prefix, int round)
        {
            string[][] keys = new string[ThreadCount][];
            for (int i = 0; i < ThreadCount; i++)
            {
                keys[i] = new string[RegistrationsPerThread];
                for (int j = 0; j < RegistrationsPerThread; j++)
                {
                    keys[i][j] = $"{prefix}.{round}.{i}.{j}";
                }
            }

            return keys;
        }

        private static IDictionary GetOperationInvokers()
        {
            PropertyInfo property = typeof(DispatchOperationRuntimeHelpers).GetProperty(
                "OperationInvokers",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotNull(property);
            return Assert.IsAssignableFrom<IDictionary>(property.GetValue(null));
        }

        private sealed class NoOpOperationInvoker : IOperationInvoker
        {
            public object[] AllocateInputs() => Array.Empty<object>();

            public ValueTask<(object returnValue, object[] outputs)> InvokeAsync(object instance, object[] inputs)
                => new ValueTask<(object returnValue, object[] outputs)>((null, Array.Empty<object>()));
        }
    }
}
