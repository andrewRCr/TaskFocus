using Caliburn.Micro;
using MaterialDesignThemes.Wpf;
using System;
using System.Net.Http;
using System.Threading.Tasks;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.ViewModels.TopPanel;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;

namespace TaskFocusDesktop.ViewModels.Dialogs
{
    public class SignInAgainDialogViewModel : DialogViewModelBase
    {
        private readonly Func<string, string, Func<bool>, Task<SignInAgainResult>> _signInAgain;

        public SignInAgainDialogViewModel(IEventAggregator events,
                                          IAppState appState,
                                          IWindowManager window,
                                          IDataState dataState,
                                          IDataService dataService,
                                          IDataHelper dataHelper,
                                          string? email,
                                          Func<string, string, Func<bool>, Task<SignInAgainResult>> signInAgain) : base(events, appState, window, dataState, dataService, dataHelper)
        {
            _signInAgain = signInAgain;
            _email = email ?? string.Empty;
            HeaderText = "SIGN IN AGAIN";
        }

        private string _email;
        public string Email
        {
            get { return _email; }
            set
            {
                _email = value;
                NotifyOfPropertyChange(() => Email);
                NotifyOfPropertyChange(() => CanSignIn);
            }
        }

        private string _password = string.Empty;
        public string Password
        {
            get { return _password; }
            set
            {
                _password = value;
                NotifyOfPropertyChange(() => Password);
                NotifyOfPropertyChange(() => CanSignIn);
            }
        }

        private bool _submitting;
        public bool CanSignIn => !_submitting && !string.IsNullOrWhiteSpace(Email) && !string.IsNullOrWhiteSpace(Password);

        // a click outside closes the dialog a moment before the shell dismisses it, and an answer can come in between
        private bool IsWanted => CanSubmit && DialogHost.IsDialogOpen(_dialogIdentifier);

        // every way of closing comes by here, so no closed dialog keeps the password
        internal override void Dismiss()
        {
            base.Dismiss();
            Password = string.Empty;
        }

        protected override async Task ProcessSubmitAction()
        {
            if (!CanSignIn) return;

            SetSubmitting(true);
            FeedbackMessage = null;
            string? error = null;
            try
            {
                error = await _signInAgain(Email, Password, () => IsWanted) switch
                {
                    SignInAgainResult.Refused => LoginWidgetViewModel.RefusedMessage,
                    SignInAgainResult.OtherAccount => "That's a different account. To switch accounts, cancel and log out.",
                    _ => null
                };
            }
            catch (Exception ex)
            {
                // only ApiRequest's own messages are meant to be read
                error = ex is HttpRequestException ? ex.Message : ApiRequest.RequestFailedMessage;
            }
            if (!IsWanted) return;

            if (error == null)
            {
                CloseDialog();
                return;
            }
            IsFeedbackError = true;
            FeedbackMessage = error;
            SetSubmitting(false);
        }

        private void SetSubmitting(bool submitting)
        {
            _submitting = submitting;
            NotifyOfPropertyChange(() => CanSignIn);
        }
    }
}
