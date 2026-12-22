using System.Threading;

namespace TaskFocusDesktop.EventModels
{
    public sealed record SignInEndedEvent(CancellationToken Session);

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
