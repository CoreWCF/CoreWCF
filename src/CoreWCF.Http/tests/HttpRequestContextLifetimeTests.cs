// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CoreWCF.Channels;
using CoreWCF.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace CoreWCF.Http.Tests
{
    public class HttpRequestContextLifetimeTests
    {
        private static readonly TimeSpan s_deadline = TimeSpan.FromSeconds(5);
        private static readonly Type s_contextType = typeof(BasicHttpBinding).Assembly.GetType("CoreWCF.Channels.HttpRequestContext", throwOnError: true);

        [Fact]
        public async Task HandleRequest_ReturnsAfterDispatcherAbortsRequest()
        {
            using var fixture = new RequestFixture();
            byte[] request = Encoding.UTF8.GetBytes(
                "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><Echo xmlns=\"urn:test\">request</Echo></s:Body></s:Envelope>");
            using var body = new MemoryStream(request);
            fixture.HttpContext.Request.Body = body;
            fixture.HttpContext.Request.ContentLength = request.Length;
            fixture.HttpContext.Request.ContentType = "text/xml; charset=utf-8";
            fixture.HttpContext.Request.Scheme = "http";
            fixture.HttpContext.Request.Host = new HostString("localhost");
            fixture.HttpContext.Request.Path = "/service";
            fixture.HttpContext.Request.Headers["SOAPAction"] = "\"urn:test/Echo\"";
            using var services = new ServiceCollection().BuildServiceProvider();
            Type channelType = s_contextType.Assembly.GetType("CoreWCF.Channels.AspNetCoreReplyChannel", throwOnError: true);
            object channel = Activator.CreateInstance(channelType, services, fixture.Settings);
            var dispatcher = new AbortingDispatcher();
            channelType.GetProperty("ChannelDispatcher").SetValue(channel, dispatcher);

            Task handleRequest = (Task)channelType.GetMethod("HandleRequest", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(channel, new object[] { fixture.HttpContext });

            await WithinDeadline(handleRequest);
            Assert.True(dispatcher.RequestDispatched);
            Assert.Equal(1, fixture.Lifetime.AbortCount);
        }

        [Fact]
        public async Task Close_CompletesReply()
        {
            using var fixture = new RequestFixture();

            await WithinDeadline(fixture.Context.CloseAsync(TestContext.Current.CancellationToken));

            await WithinDeadline(fixture.ReplySent);
            Assert.Equal(0, fixture.Lifetime.AbortCount);
        }

        [Fact]
        public async Task Abort_CompletesReply_AndRejectsAnotherReply()
        {
            using var fixture = new RequestFixture();

            fixture.Context.Abort();

            await WithinDeadline(fixture.ReplySent);
            Assert.Equal(1, fixture.Lifetime.AbortCount);
            Assert.True(fixture.Lifetime.RequestAborted.IsCancellationRequested);
            await Assert.ThrowsAsync<CommunicationObjectAbortedException>(() => fixture.Context.ReplyAsync(null, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task AbortThenClose_CompletesReply_AndDoesNotAbortAgain()
        {
            using var fixture = new RequestFixture();

            fixture.Context.Abort();
            fixture.Context.Abort();
            await WithinDeadline(fixture.Context.CloseAsync(TestContext.Current.CancellationToken));

            await WithinDeadline(fixture.ReplySent);
            Assert.Equal(1, fixture.Lifetime.AbortCount);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Abort_CompletesReply_WhenHttpAbortThrows(bool replyStarted)
        {
            using var fixture = new RequestFixture();
            if (replyStarted)
            {
                await fixture.SendReply();
            }

            var failure = new InvalidOperationException("HTTP abort failed.");
            fixture.Lifetime.AbortException = failure;

            Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => fixture.Context.Abort()));

            await WithinDeadline(fixture.ReplySent);
            await WithinDeadline(fixture.Context.CloseAsync(TestContext.Current.CancellationToken));
            Assert.Equal(1, fixture.Lifetime.AbortCount);
            Assert.Equal(replyStarted ? 1 : 0, fixture.Buffers.ReturnCount);
        }

        [Fact]
        public async Task Abort_ReleasesResponseBuffer()
        {
            using var fixture = new RequestFixture();
            await fixture.SendReply();
            fixture.Lifetime.OnAbort = () =>
            {
                Assert.False(fixture.ReplySent.IsCompleted);
                Assert.Equal(0, fixture.Buffers.ReturnCount);
            };

            fixture.Context.Abort();

            await WithinDeadline(fixture.ReplySent);
            Assert.Equal(1, fixture.Lifetime.AbortCount);
            Assert.Equal(1, fixture.Buffers.ReturnCount);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TerminalCompletion_SurvivesBufferCleanupFailure(bool abort)
        {
            using var fixture = new RequestFixture();
            await fixture.SendReply();
            var failure = new InvalidOperationException("Buffer cleanup failed.");
            fixture.Buffers.ReturnException = failure;

            if (abort)
            {
                Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => fixture.Context.Abort()));
            }
            else
            {
                Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Context.CloseAsync(TestContext.Current.CancellationToken)));
            }

            await WithinDeadline(fixture.ReplySent);
            await WithinDeadline(fixture.Context.CloseAsync(TestContext.Current.CancellationToken));
            Assert.Equal(1, fixture.Buffers.ReturnCount);
        }

        [Fact]
        public async Task ConcurrentAbortAndClose_CompletesReply()
        {
            using var fixture = new RequestFixture();
            await fixture.SendReply();
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var terminalCalls = new Task[8];
            for (int i = 0; i < terminalCalls.Length; i++)
            {
                bool abort = i % 2 == 0;
                terminalCalls[i] = Task.Run(async () =>
                {
                    await start.Task;
                    if (abort)
                    {
                        fixture.Context.Abort();
                    }
                    else
                    {
                        await fixture.Context.CloseAsync(TestContext.Current.CancellationToken);
                    }
                }, TestContext.Current.CancellationToken);
            }

            start.SetResult(true);
            await WithinDeadline(Task.WhenAll(terminalCalls));

            await WithinDeadline(fixture.ReplySent);
            Assert.Equal(1, fixture.Buffers.ReturnCount);
        }

        private static async Task WithinDeadline(Task task)
        {
            Assert.Same(task, await Task.WhenAny(task, Task.Delay(s_deadline, TestContext.Current.CancellationToken)));
            await task;
        }

        private sealed class RequestFixture : IDisposable
        {
            private readonly MemoryStream _body = new MemoryStream();

            public RequestFixture()
            {
                Type settingsType = s_contextType.Assembly.GetType("CoreWCF.Channels.HttpTransportSettings", throwOnError: true);
                object settings = Activator.CreateInstance(settingsType, nonPublic: true);
                Settings = settings;
                settingsType.GetProperty("CloseTimeout").SetValue(settings, s_deadline);
                settingsType.GetProperty("SendTimeout").SetValue(settings, s_deadline);
                settingsType.GetProperty("BufferManager").SetValue(settings, Buffers);
                settingsType.GetProperty("MaxBufferSize").SetValue(settings, 65536);
                settingsType.GetProperty("MaxReceivedMessageSize").SetValue(settings, 65536L);
                settingsType.GetProperty("AuthenticationScheme").SetValue(settings, AuthenticationSchemes.Anonymous);
                settingsType.GetProperty("MessageEncoderFactory").SetValue(settings,
                    new TextMessageEncodingBindingElement(MessageVersion.Soap11, Encoding.UTF8).CreateMessageEncoderFactory());

                var httpContext = new DefaultHttpContext();
                HttpContext = httpContext;
                httpContext.Request.Method = "POST";
                httpContext.Response.Body = _body;
                httpContext.Features.Set<IHttpRequestLifetimeFeature>(Lifetime);
                // Only setup uses reflection; lifecycle calls exercise the public RequestContext contract.
                Context = (RequestContext)s_contextType.GetMethod("CreateContext", BindingFlags.NonPublic | BindingFlags.Static)
                    .Invoke(null, new[] { settings, httpContext });
                ReplySent = (Task)s_contextType.GetProperty("ReplySent").GetValue(Context);
            }

            public RequestContext Context { get; }
            public HttpContext HttpContext { get; }
            public object Settings { get; }
            public Task ReplySent { get; }
            public RequestLifetime Lifetime { get; } = new RequestLifetime();
            public TrackingBufferManager Buffers { get; } = new TrackingBufferManager();

            public async Task SendReply()
            {
                using var message = Message.CreateMessage(MessageVersion.Soap11, "urn:reply", "response");
                await WithinDeadline(Context.ReplyAsync(message, TestContext.Current.CancellationToken));
            }

            public void Dispose()
            {
                Context.Abort();
                Lifetime.Dispose();
                _body.Dispose();
            }
        }

        private sealed class AbortingDispatcher : IServiceChannelDispatcher
        {
            public bool RequestDispatched { get; private set; }

            public Task DispatchAsync(RequestContext context)
            {
                Assert.NotNull(context.RequestMessage);
                RequestDispatched = true;
                context.Abort();
                context.RequestMessage.Close();
                return Task.CompletedTask;
            }

            public Task DispatchAsync(Message message) => throw new NotSupportedException();
        }

        private sealed class RequestLifetime : IHttpRequestLifetimeFeature, IDisposable
        {
            private readonly CancellationTokenSource _aborted = new CancellationTokenSource();
            private int _abortCount;

            public RequestLifetime() => RequestAborted = _aborted.Token;
            public CancellationToken RequestAborted { get; set; }
            public Exception AbortException { get; set; }
            public Action OnAbort { get; set; }
            public int AbortCount => _abortCount;

            public void Abort()
            {
                Interlocked.Increment(ref _abortCount);
                OnAbort?.Invoke();
                _aborted.Cancel();
                if (AbortException != null)
                {
                    throw AbortException;
                }
            }

            public void Dispose() => _aborted.Dispose();
        }

        private sealed class TrackingBufferManager : BufferManager
        {
            private int _returnCount;

            public Exception ReturnException { get; set; }
            public int ReturnCount => _returnCount;
            public override byte[] TakeBuffer(int bufferSize) => new byte[bufferSize];
            public override void Clear() { }

            public override void ReturnBuffer(byte[] buffer)
            {
                Interlocked.Increment(ref _returnCount);
                if (ReturnException != null)
                {
                    throw ReturnException;
                }
            }
        }
    }
}
