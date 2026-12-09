using Caliburn.Micro;
using System;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.ViewModels.TopPanel
{
    public class AuthWidgetViewModel : ViewModelBase
    {
        private readonly CancellationToken _session;

        public AuthWidgetViewModel(ILoggedInUserModel loggedInUser,
                                   IEventAggregator events,
                                   IAppState appState,
                                   IDataService dataService) : base(events, appState)
        {
            _session = dataService.SessionToken;
            UserFirstNameStr = loggedInUser.FirstName;
        }

        private string? _userFirstNameStr;
        public string? UserFirstNameStr
        {
            get { return _userFirstNameStr; }
            set 
            {
                _userFirstNameStr = value;
                NotifyOfPropertyChange(() => UserFirstNameStr);
            }
        }

        private string? _errorMessage;
        public string? ErrorMessage
        {
            get { return _errorMessage; }
            set
            {
                _errorMessage = value;
                NotifyOfPropertyChange(() => IsErrorMsgVisible);
                NotifyOfPropertyChange(() => ErrorMessage);
            }
        }

        public bool IsErrorMsgVisible
        {
            get =>!string.IsNullOrEmpty(ErrorMessage);         
        }

        public async Task LogOut()
        {
            try
            {
                ErrorMessage = null;
                await _events.PublishOnUIThreadAsync(new AuthStatusChangedEvent(false, _session));
            }
            catch (Exception ex)
            {
                ErrorMessage = ex.Message;
            }
        }
    }
}
