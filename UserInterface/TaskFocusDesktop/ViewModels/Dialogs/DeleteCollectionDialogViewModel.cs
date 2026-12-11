using Caliburn.Micro;
using System;
using System.Threading.Tasks;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.ViewModels.Dialogs
{
    public class DeleteCollectionDialogViewModel : DialogViewModelBase
    {
        private bool _isProjectCollection;   
        private readonly Func<ICollectionDisplayModel?> _resolveCollection;

        public DeleteCollectionDialogViewModel(IEventAggregator events,
                                               IAppState appState,
                                               IWindowManager window,
                                               IDataState dataState,
                                               IDataService dataService,
                                               IDataHelper dataHelper,
                                               bool isProjectCollection,
                                               Func<ICollectionDisplayModel?> resolveCollection,
                                               string focusedCollectionName) : base(events, appState, window, dataState, dataService, dataHelper)
        {
            _isProjectCollection = isProjectCollection;
            _resolveCollection = resolveCollection;
            FocusedCollectionName = focusedCollectionName;
            HeaderText = _isProjectCollection ? "DELETE PROJECT" : "DELETE CONTEXT";
            CollectionTypeStr = isProjectCollection ? "project  " : "context  ";
        }

        private string? _focusedCollectionName;
        public string? FocusedCollectionName
        {
            get { return _focusedCollectionName; }
            set
            {
                _focusedCollectionName = value;
                NotifyOfPropertyChange(() => FocusedCollectionName);
            }
        }

        private string? _collectionTypeStr;
        public string? CollectionTypeStr
        {
            get { return _collectionTypeStr; }
            set
            {
                _collectionTypeStr = value;
                NotifyOfPropertyChange(() => CollectionTypeStr);
            }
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

                IsFeedbackError = false;
                FeedbackMessage = null;

                _dataService.DeleteProject(SelectedProject);

                FeedbackMessage = "Project deleted!";
                if (!await TryCloseAfterSuccessAsync()) return;
                FeedbackMessage = null;   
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

                IsFeedbackError = false;
                FeedbackMessage = null;

                _dataService.DeleteContext(SelectedContext);

                FeedbackMessage = "Context deleted!";
                if (!await TryCloseAfterSuccessAsync()) return;
                FeedbackMessage = null;              
            }
        }

    }
}
