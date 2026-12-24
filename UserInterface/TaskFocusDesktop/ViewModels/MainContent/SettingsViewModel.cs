using Caliburn.Micro;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Dynamic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using TaskFocusDesktop.Commands;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusUI.Library.Data.Services;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.ViewModels.MainContent
{
    public class SettingsViewModel : TaskViewModelBase, INotifyPropertyChanged
    {
        public SettingsViewModel(IEventAggregator events,
                         IAppState appState,
                         IWindowManager window,
                         IDataState dataState,
                         IDataService dataService,
                         IDataHelper dataHelper) : base(events, appState, window, dataState, dataService, dataHelper)
        {
            dataRefreshTriggers = [
                nameof(EDataRefreshType.User), 
                nameof(EDataRefreshType.Settings),
                nameof(EDataRefreshType.SyncStatus),
                nameof(EDataRefreshType.SyncResult)];
        }

        public RelayCommand RequestUpdateEmailDialogCommand => new RelayCommand(async execute => await RequestUpdateEmailDialog());
        public RelayCommand RequestChangePasswordDialogCommand => new RelayCommand(async execute => await RequestChangePasswordDialog());
        public RelayCommand RequestManualDataSyncCommand => new RelayCommand(async execute => await ManualSync());

        private UserSettingsDisplayModel _localSettings = default!;
        public UserSettingsDisplayModel LocalSettings
        {
            get => _localSettings;
            set 
            { 
                _localSettings = value; 
                NotifyOfPropertyChange(() => LocalSettings);
            }
        }

        private UserDisplayModel _localCurrentUser = default!;
        public UserDisplayModel LocalCurrentUser
        {
            get => _localCurrentUser;
            set
            {
                _localCurrentUser = value;
                NotifyOfPropertyChange(() => LocalCurrentUser);
            }
        }

        private string? _cleanDaysTextStr;
        public string? CleanDaysTextStr
        {
            get => _cleanDaysTextStr;
            set 
            {
                _cleanDaysTextStr = value;
                NotifyOfPropertyChange(() => CleanDaysTextStr);
            }
        }

        private string? _deleteDaysTextStr;
        public string? DeleteDaysTextStr
        {
            get => _deleteDaysTextStr;
            set 
            {
                _deleteDaysTextStr = value; 
                NotifyOfPropertyChange(() => DeleteDaysTextStr);
            }
        }

        private string? _lastSyncStr;
        public string? LastSyncStr
        {
            get => _lastSyncStr; 
            set
            {
                _lastSyncStr = value;
                NotifyOfPropertyChange(() => LastSyncStr);
            }
        }

        private string? _lastSyncResultStr;
        public string? LastSyncResultStr
        {
            get => _lastSyncResultStr;
            set
            {
                _lastSyncResultStr = value;
                NotifyOfPropertyChange(() => LastSyncResultStr);
            }
        }

        private string? _nextSyncStr;
        public string? NextSyncStr
        {
            get => _nextSyncStr;
            set
            {
                _nextSyncStr = value;
                NotifyOfPropertyChange(() => NextSyncStr);
            }
        }

        private DataSyncResult _lastSyncResult;
        public DataSyncResult LastSyncResult
        {
            get => _lastSyncResult;
            set 
            {
                _lastSyncResult = value;
                NotifyOfPropertyChange(() => LastSyncResult);
            }
        }

        private bool _enableManualSyncButton;
        public bool EnableManualSyncButton
        {
            get => _enableManualSyncButton;
            set
            {
                _enableManualSyncButton = value;
                NotifyOfPropertyChange(() => EnableManualSyncButton);
            }
        }

        private async Task RequestUpdateEmailDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.UpdateEmailDialog);
            await _events.PublishOnUIThreadAsync(requestShowDialogEvent);
        }

        private async Task RequestChangePasswordDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.ChangePasswordDialog);
            await _events.PublishOnUIThreadAsync(requestShowDialogEvent);
        }

        // user-invoked manual sync request
        private async Task ManualSync()
        {
            await VerifyAuthAndRedirectIfExpired();
            EnableManualSyncButton = false;
            _dataService.InvokeSyncRequest($"{this.ToString()}: {nameof(ManualSync)}");
        }

        private void GetLastSyncStr()
        {
            DateTimeOffset lastSync = _dataService.GetDataStateLastSync();
            string dateStr = string.Empty;

            if (lastSync.DateTime.Date == DateTime.Today) dateStr = "Today";
            else if (lastSync.DateTime.Date == DateTime.Today.AddDays(-1)) dateStr = "Yesterday";
            else dateStr = lastSync.DateTime.ToShortDateString();

            LastSyncStr = dateStr + ", " + lastSync.DateTime.ToShortTimeString();
        }

        private void GetLastSyncResultStr()
        {
            string syncResultStr = string.Empty;
            DataSyncResult lastSyncResult = _dataService.GetDataStateLastSyncResult();

            if (!_dataHelper.SyncChangesDetected(lastSyncResult)) syncResultStr = "No changes to data detected.";
            else syncResultStr = $"{lastSyncResult.NumRowsInserted} rows added, {lastSyncResult.NumRowsDeleted} rows deleted, {lastSyncResult.NumRowsUpdated} rows updated.";

            LastSyncResultStr = syncResultStr;
        }

        private void GetNextPeriodicSyncTimeStr()
        {
            string nextSyncStr = string.Empty;
            DateTime lastSync = _dataService.GetDataStateLastSync().DateTime;
            DateTime nextSync = lastSync.AddSeconds(_dataService.GetSyncIntervalSeconds());

            NextSyncStr = "Today, " + nextSync.ToShortTimeString();
        }

        private void LoadSyncMetaData()
        {
            GetLastSyncStr();
            GetLastSyncResultStr();
            GetNextPeriodicSyncTimeStr();
            EnableManualSyncButton = _dataService.GetCurrentSyncStatus() != ESyncStatus.SyncInProgress;
        }

        protected override async void OnViewLoaded(object view)
        {
            base.OnViewLoaded(view);

            try
            {
                LoadLocalSettingsData();
                LoadLocalUserData();
                LoadSyncMetaData();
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

        protected void LoadLocalSettingsData()
        {
            if (_dataService.IsDataStateLoaded())
            {
                var settings = _dataService.GetDataStateUserSettings()!;
                if (settings != LocalSettings)
                {
                    if (LocalSettings != null) LocalSettings.PropertyChanged -= OnExistingSettingsPropertyChanged!;
                    LocalSettings = settings;
                    LocalSettings.PropertyChanged += OnExistingSettingsPropertyChanged!; // subscribe to property changed event
                }

                CleanDaysTextStr = LocalSettings.CleanUpDelayDays > 1 ? "days after completion" : "day after completion";
                DeleteDaysTextStr = LocalSettings.DeleteDelayDays > 1 ? "days after completion" : "day after completion";
            }
        }

        protected void LoadLocalUserData()
        {
            if (_dataService.IsDataStateLoaded())
            {
                var user = _dataService.GetDataStateCurrentUser()!;
                if (user != LocalCurrentUser)
                {
                    if (LocalCurrentUser != null) LocalCurrentUser.PropertyChanged -= OnExistingUserPropertyChanged!;
                    LocalCurrentUser = user;
                    LocalCurrentUser.PropertyChanged += OnExistingUserPropertyChanged!; // subscribe to property changed event
                }
            }
        }

        // saves updated user settings data to local data state on property change
        protected async void OnExistingSettingsPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            string? changedProperty = e.PropertyName;
            UserSettingsDisplayModel senderSettings = (UserSettingsDisplayModel)sender;

            if (!CanUseSession) return;
            using var edit = _dataService.CaptureEdit(sender, e);
            await VerifyAuthAndRedirectIfExpired();
            if (!CanUseSession) return;
            _dataService.AdmitEdit(edit);
            _dataService.UpdateSettingsData(senderSettings);
        }

        // saves updated user data to local data state on property change
        protected async void OnExistingUserPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            string? changedProperty = e.PropertyName;
            UserDisplayModel senderUser = (UserDisplayModel)sender;

            // will only be triggered by name changes; other properties handled via dialogs
            if (!CanUseSession) return;
            using var edit = _dataService.CaptureEdit(sender, e);
            await VerifyAuthAndRedirectIfExpired();
            if (!CanUseSession) return;
            _dataService.AdmitEdit(edit);
            _dataService.UpdateUserNameData(senderUser);         
        }

        protected override bool HandleDataStateChanged(string propertyName, IDataState dataState)
        {
            if (!dataRefreshTriggers.Contains(propertyName) || ActiveMainContentView != ViewCatalog.MainContentView.Settings)
            {
                return false;
            }

            // every sync comes by here, so what is already shown stays: showing it again puts the saved name over one being typed
            LoadLocalSettingsData();
            LoadLocalUserData();
            LoadSyncMetaData();

            return true;
        }

        internal override void StopWatchingTaskData()
        {
            StopWatchingSettings();
            base.StopWatchingTaskData();
        }

        private void StopWatchingSettings()
        {
            if (LocalCurrentUser != null) LocalCurrentUser.PropertyChanged -= OnExistingUserPropertyChanged!;
            if (LocalSettings != null) LocalSettings.PropertyChanged -= OnExistingSettingsPropertyChanged!;
        }

        // ViewSwitchedEvent handler
        public override async Task HandleAsync(ViewSwitchedEvent message, CancellationToken cancellationToken)
        {
            if (message.SwitchedContentPanel == ViewCatalog.ContentPanel.MainContent && 
                ActiveMainContentView == ViewCatalog.MainContentView.Settings)
            {
                StopWatchingSettings();
            }

            await base.HandleAsync(message, cancellationToken);
        }
    }
}
