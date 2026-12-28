using Caliburn.Micro;
using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.ViewModels.Dialogs
{
    public class NewTaskDialogViewModel : DialogViewModelBase
    {
        public NewTaskDialogViewModel(IEventAggregator events,
                                      IAppState appState,
                                      IWindowManager window,
                                      IDataState dataState,
                                      IDataService dataService,
                                      IDataHelper dataHelper,
                                      string? focusedProjectName = null,
                                      string? focusedContextName = null) : base(events, appState, window, dataState, dataService, dataHelper)
        {
            HeaderText = "ADD NEW TASK";
            NewTask = new TaskDisplayModel();

            // context-awareness: if on Projects or Contexts pages and have highlighted in the UI a particular one, pre-populate field
            if (focusedProjectName != null) { NewTask.ProjectName = focusedProjectName; }
            else if (focusedContextName != null) { NewTask.ContextName = focusedContextName; }
        }

        private TaskDisplayModel? _newTask;
        private bool _submitted;
        public TaskDisplayModel? NewTask
        {
            get { return _newTask; }
            set
            {
                _newTask = value;
                NotifyOfPropertyChange(() => NewTask);
            }
        }

        public string? ProjectInput { get; set; }
        public string? ContextInput { get; set; }

        private bool _userHasProjects;
        public bool UserHasProjects
        {
            get { return _userHasProjects; }
            set
            {
                _userHasProjects = value;
                NotifyOfPropertyChange(() => UserHasProjects);
            }
        }

        private bool _userHasContexts;
        public bool UserHasContexts
        {
            get { return _userHasContexts; }
            set
            {
                _userHasContexts = value;
                NotifyOfPropertyChange(() => UserHasContexts);
            }
        }

        protected override async void OnViewLoaded(object view)
        {
            try
            {
                // load projects / contexts (not tasks)
                LoadLocalProjectData();
                LoadLocalContextData();
                UserHasProjects = LocalProjects != null ? LocalProjects.Count > 0 : false;
                UserHasContexts = LocalContexts != null ? LocalContexts.Count > 0 : false;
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

        protected override async Task ProcessSubmitAction()
        {
            if (_submitted) return;

            var error = CollectionNames.LengthError(ProjectInput, true)
                ?? CollectionNames.LengthError(NewTask?.ProjectName, true)
                ?? CollectionNames.LengthError(ContextInput, false)
                ?? CollectionNames.LengthError(NewTask?.ContextName, false);
            if (error != null)
            {
                IsFeedbackError = true;
                FeedbackMessage = error;
                return;
            }

            if (_dataService.GetDataStateTasks() == null)
            {
                IsFeedbackError = true;
                FeedbackMessage = "Tasks are still loading. Please try again.";
                return;
            }

            if (NewTask != null)
            {
                if (string.IsNullOrWhiteSpace(NewTask.TaskName))
                {
                    IsFeedbackError = true;
                    FeedbackMessage = "Task name cannot be empty; please try again.";
                }
                else
                {
                    _submitted = true;
                    IsFeedbackError = false;
                    FeedbackMessage = null;

                    // the pickers know only names. the window's own lists still have the one that was picked, even if it was renamed elsewhere
                    // since; the copy takes the new name, which the pickers would show as nothing picked
                    var task = NewTask.Clone();
                    task.ProjectId = OnlyId(LocalProjects, task.ProjectName);
                    task.ContextId = OnlyId(LocalContexts, task.ContextName);
                    try { _dataService.AddTask(task); }
                    catch
                    {
                        _submitted = false;
                        throw;
                    }

                    FeedbackMessage = "Task added!";
                    if (!await TryCloseAfterSuccessAsync()) return;
                    FeedbackMessage = null;
                    NewTask = null;
                }
            }
        }

        // of two with the same name there is no telling which was picked, so the task goes by the name alone
        private static int? OnlyId(IEnumerable<ICollectionDisplayModel>? rows, string? name) =>
            rows?.Where(row => row.Name == name).Take(2).ToArray() is [var only] ? only.Id : null;
    }
}
