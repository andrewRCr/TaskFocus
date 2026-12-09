using Caliburn.Micro;
using System;
using System.Dynamic;
using System.Threading.Tasks;
using System.Windows;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Models;
using Windows.Security.Credentials;

namespace TaskFocusDesktop.ViewModels.TopPanel
{
    public class LoginWidgetViewModel : ViewModelBase
    {
        private string _username = string.Empty;
        private string _password = string.Empty;
        private IAPIHelper _apiHelper;
        protected IWindowManager _window;
        protected IDataService _dataService;
        private string? _errorMessage;
        private const string _resourceName = "TaskFocus";

        public LoginWidgetViewModel(IAPIHelper aPIHelper,
                            IWindowManager window,
                            IEventAggregator events,
                            IAppState appState,
                            IDataService dataService) : base(events, appState)
        {
            _apiHelper = aPIHelper;
            _window = window;
            _dataService = dataService;
        }

        private bool _enableLoginFormControls;
        public bool EnableLoginFormControls
        {
            get => _enableLoginFormControls;
            set 
            { 
                _enableLoginFormControls = value; 
                NotifyOfPropertyChange(() => EnableLoginFormControls);
            }
        }

        public string Username
        {
            get => _username;
            set
            {
                _username = value;
                NotifyOfPropertyChange(() => Username);
                NotifyOfPropertyChange(() => CanLogIn);
            }
        }

        public string Password
        {
            get => _password;
            set
            {
                _password = value;
                NotifyOfPropertyChange(() => Password);
                NotifyOfPropertyChange(() => CanLogIn);
            }
        }

        public bool IsErrorMsgVisible
        {
            get => !string.IsNullOrEmpty(ErrorMessage);
        }

        public string? ErrorMessage
        {
            get => _errorMessage;
            set
            {
                _errorMessage = value;
                NotifyOfPropertyChange(() => IsErrorMsgVisible);
                NotifyOfPropertyChange(() => ErrorMessage);
            }
        }

        public bool CanLogIn
        {
            get => !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);
        }

        private static PasswordCredential? GetCredentialFromLocker()
        {
            try
            {
                var vault = new PasswordVault();
                var credentials = vault.FindAllByResource(_resourceName);
                return credentials.Count > 0 ? credentials[0] : null;
            }
            catch (Exception) { return null; }
        }

        internal static void ForgetSavedSignIn()
        {
            RemoveSavedSignIns();
        }

        private static void RemoveSavedSignIns(string? usernameToKeep = null)
        {
            try
            {
                var vault = new PasswordVault();
                foreach (var credential in vault.FindAllByResource(_resourceName))
                {
                    try
                    {
                        if (usernameToKeep == null ||
                            !string.Equals(credential.UserName, usernameToKeep, StringComparison.OrdinalIgnoreCase))
                        {
                            vault.Remove(credential);
                        }
                    }
                    catch (Exception) { } // one failed removal should still allow the others
                }
            }
            catch (Exception) { } // the locker may be empty or unavailable
        }

        protected override async void OnViewLoaded(object view)
        {
            base.OnViewLoaded(view);

            if (!_appState.ShouldAutoLogin)
            {
                EnableLoginFormControls = true;
                return;
            }

            try
            {
                // check for stored credentials
                var loginCredential = GetCredentialFromLocker();
                if (loginCredential != null)
                {
                    loginCredential.RetrievePassword();
                    Username = loginCredential.UserName;
                    Password = loginCredential.Password;
                }
                if (loginCredential != null && CanLogIn) { await LogIn(); }
                else { EnableLoginFormControls = true; }
            }
            catch (Exception ex)
            {
                dynamic settings = new ExpandoObject();
                settings.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                settings.ResizeMode = ResizeMode.NoResize;
                settings.Title = "Exception!";

                var status = IoC.Get<StatusInfoViewModel>();
                status.UpdateMessage($"{ex.Source} threw an exception:", ex.Message);
                await _window.ShowDialogAsync(status, null, settings);
                await TryCloseAsync();
            }
        }

        public async Task LogIn()
        {
            var session = _dataService.SessionToken;
            try
            {
                ErrorMessage = null;
                EnableLoginFormControls = false;
                // raise show login notify message event for home view to handle (auth processing, please wait...)
                await _events.PublishOnUIThreadAsync(new LoginNotifyEvent());

                if (session.IsCancellationRequested) return;

                // run pre-login checks
                UserModel attemptLoginUserModel = new UserModel { Email = Username };
                bool exists = await _dataService.CheckUserExists(attemptLoginUserModel);
                if (session.IsCancellationRequested) return;
                if (!exists)
                {
                    _appState.AlertMessage = "No matching user found.";
                    await _events.PublishOnUIThreadAsync(new AuthErrorNotifyEvent());
                }
                else
                {
                    bool confirmed = await _dataService.CheckUserEmailConfirmed(attemptLoginUserModel);
                    if (session.IsCancellationRequested) return;
                    if (!confirmed)
                    {
                        _appState.AlertMessage = "Please confirm your email address before logging in.";
                        await _events.PublishOnUIThreadAsync(new UnconfirmedEmailNotifyEvent(attemptLoginUserModel.Email));
                    }
                    else
                    {
                        // attempt log in
                        var result = await _apiHelper.AuthenticateAsync(Username, Password);
                        if (session.IsCancellationRequested) return;
                        if (result == null)
                        {
                            _appState.AlertMessage = "There was an error when attempting to log in. Please try again.";
                            await _events.PublishOnUIThreadAsync(new AuthErrorNotifyEvent());
                        }
                        else
                        {
                            // capture user info
                            await _apiHelper.GetLoggedInUserInfoAsync(result.AccessToken);

                            if (session.IsCancellationRequested) return;

                            // save the credential to the credential manager
                            var vault = new PasswordVault();
                            vault.Add(new PasswordCredential(_resourceName, Username, Password));
                            RemoveSavedSignIns(Username);

                            // raise auth status log on event for shell view to handle
                            await _events.PublishOnUIThreadAsync(new AuthStatusChangedEvent(true, session));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (session.IsCancellationRequested) return;
                ErrorMessage = ex.Message;
                Console.WriteLine(ex.Message.ToString());
                _appState.AlertMessage = ex.Message;
                await _events.PublishOnUIThreadAsync(new AuthErrorNotifyEvent());
            }
            finally
            {
                EnableLoginFormControls = true;
            }
        }
    }
}
