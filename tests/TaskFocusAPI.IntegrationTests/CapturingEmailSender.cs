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

        internal Func<Task>? BeforeSend { get; set; }

        protected override async Task SendMessageAsync(MimeMessage message)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new IOException("Mail delivery interrupted.");
            }
            if (BeforeSend is not null) await BeforeSend();
            Messages.Enqueue(message);
        }
    }
}
