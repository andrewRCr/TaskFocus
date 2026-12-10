using Caliburn.Micro;
using System;
using System.Collections.Generic;
using System.Linq;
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
        private int _focusedCollectionId;

        public DeleteCollectionDialogViewModel(IEventAggregator events,
                                               IAppState appState,
                                               IWindowManager window,
                                               IDataState dataState,
                                               IDataService dataService,
                                               IDataHelper dataHelper,
                                               bool isProjectCollection,
                                               int focusedCollectionId,
                                               string focusedCollectionName) : base(events, appState, window, dataState, dataService, dataHelper)
        {
            _isProjectCollection = isProjectCollection;
            _focusedCollectionId = focusedCollectionId;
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
                SelectedProject = _dataService.GetDataStateProjects()?.Find(x => x.Id == _focusedCollectionId);
                if (SelectedProject == null)
                {
                    IsFeedbackError = true;
                    FeedbackMessage = "This project is no longer available.";
                    return;
                }

                IsFeedbackError = false;
                FeedbackMessage = null;

                DeleteAndSaveShifts(SelectedProject, _dataService.GetDataStateProjects,
                    _dataService.DeleteProject, _dataService.UpdateProjectData);

                FeedbackMessage = "Project deleted!";
                if (!await TryCloseAfterSuccessAsync()) return;
                FeedbackMessage = null;   
            }
            else
            {
                SelectedContext = _dataService.GetDataStateContexts()?.Find(x => x.Id == _focusedCollectionId);
                if (SelectedContext == null)
                {
                    IsFeedbackError = true;
                    FeedbackMessage = "This context is no longer available.";
                    return;
                }

                IsFeedbackError = false;
                FeedbackMessage = null;

                DeleteAndSaveShifts(SelectedContext, _dataService.GetDataStateContexts,
                    _dataService.DeleteContext, _dataService.UpdateContextData);

                FeedbackMessage = "Context deleted!";
                if (!await TryCloseAfterSuccessAsync()) return;
                FeedbackMessage = null;              
            }
        }

        private void DeleteAndSaveShifts<T>(T selected, Func<List<T>?> getRows, Action<T> delete, Action<T> save)
            where T : class, ICollectionDisplayModel
        {
            var before = getRows()!.ToDictionary(row => row, row => row.OrderIndex);
            delete(selected);
            if (!CanUseSession || getRows() is not { } remaining) return;

            // index notifications also run during pulls, so the local delete owns these writes
            var shifted = remaining.Where(row => before.TryGetValue(row, out var index) && row.OrderIndex != index).ToArray();
            foreach (var row in shifted) save(row);
        }
    }
}
