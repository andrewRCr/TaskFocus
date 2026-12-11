using Caliburn.Micro;
using MaterialDesignThemes.Wpf;
using System;
using System.Threading.Tasks;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.ViewModels.Dialogs
{
    public class RenameCollectionDialogViewModel : DialogViewModelBase
    {
        private bool _isProjectCollection; 
        private readonly Func<ICollectionDisplayModel?> _resolveCollection;

        public RenameCollectionDialogViewModel(IEventAggregator events,
                                               IAppState appState,
                                               IWindowManager window,
                                               IDataState dataState,
                                               IDataService dataService,
                                               IDataHelper dataHelper,
                                               bool isProjectCollection,
                                               Func<ICollectionDisplayModel?> resolveCollection,
                                               string? focusedCollectionName) : base(events, appState, window, dataState, dataService, dataHelper)
        {
            _isProjectCollection = isProjectCollection;
            _resolveCollection = resolveCollection;
            if (focusedCollectionName != null) { UpdatedCollectionName = focusedCollectionName; }
            HeaderText = _isProjectCollection ? "RENAME PROJECT" : "RENAME CONTEXT";
            HeaderIconKind = _isProjectCollection ? PackIconKind.ClipboardText : PackIconKind.Animation;
        }

        private PackIconKind _headerIconKind;
        public PackIconKind HeaderIconKind
        {
            get { return _headerIconKind; }
            set
            {
                _headerIconKind = value;
                NotifyOfPropertyChange(() => HeaderIconKind);
            }
        }

        protected override void CloseDialog()
        {
            UpdatedCollectionName = null;
            base.CloseDialog();
        }

        protected override async Task ProcessSubmitAction()
        {
            var value = _resolveCollection();
            var kind = _isProjectCollection ? "project" : "context";
            using var attempt = value == null ? null : _dataService.CaptureRename(value, UpdatedCollectionName ?? string.Empty);
            FeedbackMessage = value == null ? $"This {kind} is no longer available." : _dataService.SaveCollectionRename(attempt);
            IsFeedbackError = FeedbackMessage != null;
            if (IsFeedbackError) return;

            FeedbackMessage = _isProjectCollection ? "Project renamed!" : "Context renamed!";
            if (!await TryCloseAfterSuccessAsync()) return;
            FeedbackMessage = null;
            UpdatedCollectionName = null;
        }
    }
}
