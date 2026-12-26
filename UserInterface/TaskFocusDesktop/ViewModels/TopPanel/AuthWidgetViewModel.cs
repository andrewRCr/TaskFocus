using Caliburn.Micro;
using System;
using System.Threading;
using System.Threading.Tasks;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.ViewModels.TopPanel
{
    public class AuthWidgetViewModel : ViewModelBase
    {
        private readonly CancellationToken _session;
        private readonly string? _signedInFirstName;
        private readonly IDataService _dataService;
        private readonly IDataState _dataState;

        public AuthWidgetViewModel(ILoggedInUserModel loggedInUser,
                                   IEventAggregator events,
                                   IAppState appState,
                                   IDataService dataService,
                                   IDataState dataState) : base(events, appState)
        {
            _dataService = dataService;
            _dataState = dataState;
            _session = dataService.SessionToken;
            _signedInFirstName = loggedInUser.FirstName;
            RefreshFirstName();
        }

        protected override Task OnActivateAsync(CancellationToken cancellationToken)
        {
            _dataState.DataStateChanged += OnDataStateChanged;
            RefreshFirstName();
            return base.OnActivateAsync(cancellationToken);
        }

        protected override Task OnDeactivateAsync(bool close, CancellationToken cancellationToken)
        {
            _dataState.DataStateChanged -= OnDataStateChanged;
            return base.OnDeactivateAsync(close, cancellationToken);
        }

        private void OnDataStateChanged(string propertyName, IDataState dataState)
        {
            // a save can leave the working user unchanged and only report sync completion
            bool saved = propertyName == nameof(EDataRefreshType.SyncStatus) &&
                         _dataService.GetCurrentSyncStatus() == ESyncStatus.Synchronized;
            if (propertyName != nameof(EDataRefreshType.User) && !saved) return;

            Execute.BeginOnUIThread(() =>
            {
                if (IsActive) RefreshFirstName();
            });
        }

        private void RefreshFirstName()
        {
            if (_session.IsCancellationRequested) return;
            var user = _dataService.GetDataStateCurrentUser();
            var firstName = user is null ? _signedInFirstName : user.FirstName;
            if (UserFirstNameStr != firstName) UserFirstNameStr = firstName;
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
