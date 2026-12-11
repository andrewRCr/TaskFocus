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
            if (_isProjectCollection)
            {
                SelectedProject = _resolveCollection() as ProjectDisplayModel;
                if (SelectedProject == null)
                {
                    IsFeedbackError = true;
                    FeedbackMessage = "This project is no longer available.";
                    return;
                }

                using var attempt = _dataService.CaptureRename(SelectedProject, UpdatedCollectionName ?? string.Empty);
                if (string.IsNullOrWhiteSpace(UpdatedCollectionName))
                {
                    IsFeedbackError = true;
                    FeedbackMessage = "Project name cannot be empty; please try again.";
                }
                else if (!_dataHelper.IsNewProjectNameUnique(UpdatedCollectionName!))
                {
                    IsFeedbackError = true;
                    FeedbackMessage = "Project names must be unique; please try again.";
                }
                else
                {
                    IsFeedbackError = false;
                    FeedbackMessage = null;

                    _dataService.ApplyRename(SelectedProject, attempt, UpdatedCollectionName!);
                    _dataService.AdmitEdit(attempt);
                    _dataService.UpdateProjectData(SelectedProject);

                    FeedbackMessage = "Project renamed!";
                    if (!await TryCloseAfterSuccessAsync()) return;
                    FeedbackMessage = null;
                    UpdatedCollectionName = null;
                }
            }
            else
            {
                SelectedContext = _resolveCollection() as ContextDisplayModel;
                if (SelectedContext == null)
                {
                    IsFeedbackError = true;
                    FeedbackMessage = "This context is no longer available.";
                    return;
                }

                using var attempt = _dataService.CaptureRename(SelectedContext, UpdatedCollectionName ?? string.Empty);
                if (string.IsNullOrWhiteSpace(UpdatedCollectionName))
                {
                    IsFeedbackError = true;
                    FeedbackMessage = "Context name cannot be empty; please try again.";
                }
                else if (!_dataHelper.IsNewContextNameUnique(UpdatedCollectionName!))
                {
                    IsFeedbackError = true;
                    FeedbackMessage = "Context names must be unique; please try again.";
                }
                else
                {
                    IsFeedbackError = false;
                    FeedbackMessage = null;

                    _dataService.ApplyRename(SelectedContext, attempt, UpdatedCollectionName!);
                    _dataService.AdmitEdit(attempt);
                    _dataService.UpdateContextData(SelectedContext);

                    FeedbackMessage = "Context renamed!";
                    if (!await TryCloseAfterSuccessAsync()) return;
                    FeedbackMessage = null;
                    UpdatedCollectionName = null;
                }
            }
        }
    }
}
