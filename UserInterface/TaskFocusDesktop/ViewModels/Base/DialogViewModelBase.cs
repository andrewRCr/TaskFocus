using Caliburn.Micro;
using MaterialDesignThemes.Wpf;
using System;
using System.Threading.Tasks;
using TaskFocusDesktop.Commands;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.Utilities;

namespace TaskFocusDesktop.ViewModels.Base
{
    public class DialogViewModelBase : TaskViewModelBase
    {
        protected const string _dialogIdentifier = "ShellDialogHost";
        protected const double _successMsgDisplaySec = 0.65;

        public DialogViewModelBase(IEventAggregator events,
                           IAppState appState,
                           IWindowManager window,
                           IDataState dataState,
                           IDataService dataService,
                           IDataHelper dataHelper) : base(events, appState, window, dataState, dataService, dataHelper)
        {
            _events = events;
            _window = window;
            _dataService = dataService;
            _dataHelper = dataHelper;
        }

        private bool _dismissed;
        protected bool CanSubmit => !_dismissed && CanUseSession;

        internal virtual void Dismiss() => _dismissed = true;

        public RelayCommand ProcessSubmitActionCommand => new RelayCommand(async execute =>
        {
            if (CanSubmit) await ProcessSubmitAction();
        });
        public RelayCommand CloseDialogCommand => new RelayCommand(execute => CloseDialog());

        private string? _feedbackMessage;
        public string? FeedbackMessage
        {
            get { return _feedbackMessage; }
            set 
            {
                _feedbackMessage = value; 
                NotifyOfPropertyChange(() => FeedbackMessage);
            }
        }

        private bool _isFeedbackError = false;
        public bool IsFeedbackError
        {
            get { return _isFeedbackError; }
            set 
            { 
                _isFeedbackError = value; 
                NotifyOfPropertyChange(()=> IsFeedbackError);
            }
        }

        private string? _newCollectionPlaceholderText;
        public string? NewCollectionPlaceholderText
        {
            get { return _newCollectionPlaceholderText; }
            set 
            { 
                _newCollectionPlaceholderText = value; 
                NotifyOfPropertyChange(() => NewCollectionPlaceholderText);
            }
        }

        private string? _newCollectionName;
        public string? NewCollectionName
        {
            get { return _newCollectionName; }
            set
            {
                _newCollectionName = value;
                NotifyOfPropertyChange(() => NewCollectionName);
            }
        }

        private string? _updatedCollectionName;
        public string? UpdatedCollectionName
        {
            get { return _updatedCollectionName; }
            set 
            { 
                _updatedCollectionName = value; 
                NotifyOfPropertyChange(() => UpdatedCollectionName);
            }
        }

        private string? _currentCollectionName;
        public string? CurrentCollectionName
        {
            get { return _currentCollectionName; }
            set 
            { 
                _currentCollectionName = value; 
                NotifyOfPropertyChange(() => CurrentCollectionName);
            }
        }

        private string? _headerText;
        public string? HeaderText
        {
            get { return _headerText; }
            set
            {
                _headerText = value;
                NotifyOfPropertyChange(() => HeaderText);
            }
        }

        protected virtual void CloseDialog()
        {
            if (!CanSubmit) return;
            Dismiss();
            FeedbackMessage = null;
            IsFeedbackError = false;
            DialogHost.Close(_dialogIdentifier);
        }

        protected async Task<bool> TryCloseAfterSuccessAsync()
        {
            if (!CanSubmit) return false;

            var dialog = DialogHost.GetDialogSession(_dialogIdentifier);
            await Task.Delay(TimeSpan.FromSeconds(_successMsgDisplaySec));
            if (!CanSubmit || dialog is not { IsEnded: false }) return false;

            dialog.Close();
            return true;
        }

        protected async virtual Task ProcessSubmitAction()
        {
            await Task.CompletedTask;
        }
    }
}
