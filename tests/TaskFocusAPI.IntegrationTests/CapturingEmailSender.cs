using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using MimeKit;
using TaskFocusAPI.Library.Utilities;

namespace TaskFocusAPI.IntegrationTests
{
    internal sealed class CapturingEmailSender(IConfiguration configuration) : EmailSender(configuration)
    {
        internal ConcurrentQueue<MimeMessage> Messages { get; } = new();

        internal bool FailNext { get; set; }

        protected override Task SendMessageAsync(MimeMessage message)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new IOException("Mail delivery interrupted.");
            }
            Messages.Enqueue(message);
            return Task.CompletedTask;
        }
    }
}
