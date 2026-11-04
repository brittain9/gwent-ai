using System;
using System.Collections.Generic;
using System.Net;
using GwentAI.Practice;
using Xunit;

namespace GwentAI.Tests
{
    // ArenaPost.Send: an arena result is posted again only when the request
    // never reached the server, so a run never counts one game twice.
    public class ArenaPostTests
    {
        private static Func<string> Answers(params Exception[] failures)
        {
            int call = 0;
            return () =>
            {
                Exception failure = call < failures.Length ? failures[call] : null;
                call++;
                if (failure != null)
                {
                    throw failure;
                }
                return "{}";
            };
        }

        private static WebException Failure(WebExceptionStatus status)
        {
            return new WebException("failed: " + status, status);
        }

        [Fact]
        public void APostThatSucceedsIsPostedOnce()
        {
            List<int> waits = new List<int>();
            Assert.Equal("posted", ArenaPost.Send(Answers(), waits.Add));
            Assert.Empty(waits);
        }

        [Fact]
        public void AnUnreachedServerIsTriedAgainAfterLongerWaits()
        {
            List<int> waits = new List<int>();
            string status = ArenaPost.Send(Answers(Failure(WebExceptionStatus.ConnectFailure), Failure(WebExceptionStatus.NameResolutionFailure)), waits.Add);
            Assert.Equal("posted on attempt 3", status);
            Assert.Equal(new[] { 1000, 2000 }, waits);
        }

        [Fact]
        public void ThreeRetriesThenTheFailureIsReported()
        {
            List<int> waits = new List<int>();
            WebException down = Failure(WebExceptionStatus.ConnectFailure);
            string status = ArenaPost.Send(Answers(down, down, down, down, down), waits.Add);
            Assert.Equal("not posted after 4 attempts: failed: ConnectFailure", status);
            Assert.Equal(new[] { 1000, 2000, 3000 }, waits);
        }

        // The server may have counted the result: an answer, a timeout or a
        // cut connection is never sent again.
        [Theory]
        [InlineData(WebExceptionStatus.ProtocolError)]
        [InlineData(WebExceptionStatus.Timeout)]
        [InlineData(WebExceptionStatus.ReceiveFailure)]
        [InlineData(WebExceptionStatus.ConnectionClosed)]
        public void AFailureThatMayHaveReachedTheServerIsNotSentAgain(WebExceptionStatus status)
        {
            List<int> waits = new List<int>();
            Assert.Equal($"not posted after 1 attempt: failed: {status}", ArenaPost.Send(Answers(Failure(status)), waits.Add));
            Assert.Empty(waits);
        }

        [Fact]
        public void AnyOtherErrorIsReportedNotThrown()
        {
            Assert.Equal("not posted after 1 attempt: boom", ArenaPost.Send(Answers(new InvalidOperationException("boom")), wait => { }));
        }
    }
}
