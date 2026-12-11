using Caliburn.Micro;
using System.Threading.Tasks;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.ViewModels.Dialogs
{
    public class NewContextDialogViewModel : DialogViewModelBase
    {
        public NewContextDialogViewModel(IEventAggregator events,
                                         IAppState appState,
                                         IWindowManager window,
                                         IDataState dataState,
                                         IDataService dataService,
                                         IDataHelper dataHelper) : base(events, appState, window, dataState, dataService, dataHelper)
        {
            NewCollectionPlaceholderText = "Context Name";
            HeaderText = "ADD NEW CONTEXT";
        }

        protected override void CloseDialog()
        {
            NewCollectionName = null;
            base.CloseDialog();
        }

        protected override async Task ProcessSubmitAction()
        {
            if (_dataService.GetDataStateContexts() == null)
            {
                IsFeedbackError = true;
                FeedbackMessage = "Contexts are still loading. Please try again.";
            }
            else if (string.IsNullOrWhiteSpace(NewCollectionName))
            {
                IsFeedbackError = true;
                FeedbackMessage = "Context name cannot be empty; please try again.";
            }
            else if (CollectionNames.LengthError(NewCollectionName, false) is { } error)
            {
                IsFeedbackError = true;
                FeedbackMessage = error;
            }
            else if (!_dataHelper.IsNewContextNameUnique(NewCollectionName!))
            {
                IsFeedbackError = true;
                FeedbackMessage = "Context names must be unique; please try again.";
            }
            else
            {
                IsFeedbackError = false;
                FeedbackMessage = null;

                var newContext = new ContextModel { ContextName = NewCollectionName! };
                //await _dataService.AddContext(newContext);
                _dataService.AddContext(newContext);

                FeedbackMessage = "Context added!";
                if (!await TryCloseAfterSuccessAsync()) return;
                FeedbackMessage = null;
                NewCollectionName = null;
            }
        }
    }
}
