using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Configuration;
using MimeKit;
using System;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusAPI.Library.Models;

namespace TaskFocusAPI.Library.Utilities
{
    public class EmailSender : IEmailSender
    {
        private readonly IConfiguration _config;

        public EmailSender(IConfiguration config)
        {
            _config = config;
        }

        public Task SendConfirmationLinkAsync(UserModel recipientUser,
            string confirmationLink) => SendEmailAsync(recipientUser, "Confirm your email",
            $"Please confirm your account by <a href='{HtmlEncoder.Default.Encode(confirmationLink)}'>clicking here</a>.");

        public Task SendPasswordResetLinkAsync(UserModel recipientUser,
            string resetLink) => SendEmailAsync(recipientUser, "Reset your password",
            $"Hello,<br><br>Please reset your password by <a href='{HtmlEncoder.Default.Encode(resetLink)}'>clicking here</a>.");

        public Task SendEmailAsync(UserModel recipientUser, string subject, string message)
        {
            return IsDemoAddress(recipientUser) ? Task.CompletedTask :
                SendMessageAsync(CreateMessage(recipientUser, subject, message));
        }

        protected virtual Task SendMessageAsync(MimeMessage message) =>
            DeliverAsync(message, "smtp.zeptomail.com", 465, ReadKeyAsync, TimeSpan.FromSeconds(30));

        private async Task<string> ReadKeyAsync(CancellationToken ct)
        {
            var secretsClient = new SecretClient(new Uri(_config["AzureKeyVaultUrl"]), new DefaultAzureCredential());
            string emailAuthKey = (await secretsClient.GetSecretAsync("ZeptoMailAuthKey", cancellationToken: ct)).Value.Value;
            return string.IsNullOrWhiteSpace(emailAuthKey) ? throw new InvalidOperationException("The mail key is empty.") : emailAuthKey;
        }

        private static bool IsDemoAddress(UserModel user) =>
            user.Email?.EndsWith("@demo.invalid", StringComparison.OrdinalIgnoreCase) == true;

        private MimeMessage CreateMessage(UserModel recipientUser, string subject, string message)
        {
            var email = new MimeMessage();
            email.From.Add(new MailboxAddress(_config["Email:FromName"], _config["Email:FromAddress"]));
            string recipientFullName = (recipientUser.FirstName + " " + recipientUser.LastName).Trim();
            email.To.Add(new MailboxAddress(recipientFullName, recipientUser.Email));
            email.Subject = subject;

            email.Body = new TextPart("html") { Text = message };
            return email;
        }

        // the limit covers everything up to the server taking the message
        internal static async Task DeliverAsync(MimeMessage email, string host, int port,
            Func<CancellationToken, Task<string>> readKey, TimeSpan limit)
        {
            using var timeout = new CancellationTokenSource(limit);
            string emailAuthKey = await readKey(timeout.Token);
            using var client = new SmtpClient();
            await client.ConnectAsync(host, port, true, timeout.Token);
            await client.AuthenticateAsync("emailapikey", emailAuthKey, timeout.Token);
            await client.SendAsync(email, timeout.Token);
            try { await client.DisconnectAsync(true, timeout.Token); }
            catch (Exception) { } // the server has the message, so a failed goodbye must not report it unsent
        }
    }
}
