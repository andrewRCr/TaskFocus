using System;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusDesktop.Utilities;

namespace TaskFocusDesktop.EventModels
{
    // SignInAgain takes the address, the password and whether its answer is still wanted
    public sealed record SignInEndedEvent(CancellationToken Session,
        Func<string, string, Func<bool>, Task<SignInAgainResult>> SignInAgain);

    public class AuthStatusChangedEvent
    {
        public bool NewAuthStatus { get; set; }

        public CancellationToken Session { get; }
        public string? UpdatedEmail { get; }
        public bool PasswordUpdated { get; }
        public bool RequiresLogin => UpdatedEmail != null || PasswordUpdated;

        public AuthStatusChangedEvent(bool newAuthStatus, CancellationToken session, string? updatedEmail = null, bool passwordUpdated = false)
        {
            Session = session;
            UpdatedEmail = updatedEmail;
            PasswordUpdated = passwordUpdated;
            NewAuthStatus = newAuthStatus; 
        }
    }
}
