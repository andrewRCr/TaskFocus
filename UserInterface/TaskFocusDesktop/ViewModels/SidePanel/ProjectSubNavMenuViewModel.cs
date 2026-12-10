using Caliburn.Micro;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using TaskFocusDesktop.Commands;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.ViewModels.SidePanel
{
    public class ProjectSubNavMenuViewModel : TaskViewModelBase, INotifyPropertyChanged
    {
        public ProjectSubNavMenuViewModel(IEventAggregator events,
                                          IAppState appState,
                                          IWindowManager window,
                                          IDataState dataState,
                                          IDataService dataService,
                                          IDataHelper dataHelper) : base(events, appState, window, dataState, dataService, dataHelper)
        {
            AppWindowHeight = (int)appState.AppWindowHeight;
        }

        public RelayCommand SelectedProjectChangedCommand => new RelayCommand(async execute => await OnSelectedProjectChanged());
        public RelayCommand RequestAddNewProjectDialogCommand => new RelayCommand(async execute => await RequestAddNewProjectDialog());
        public RelayCommand RequestDeleteSelectedProjectDialogCommand => new RelayCommand(async execute => await RequestDeleteSelectedProjectDialog());
        public RelayCommand RequestRenameSelectedProjectDialogCommand => new RelayCommand(async execute => await RequestRenameSelectedProjectDialog());

        private int _projectCount;
        public int ProjectCount
        {
            get { return _projectCount; }
            set
            {
                _projectCount = value;
                NotifyOfPropertyChange(() => ProjectCount);
            }
        }

        private int _maxSubNavMenuHeight;
        public int MaxSubNavMenuHeight
        {
            get { return _maxSubNavMenuHeight; }
            set
            {
                _maxSubNavMenuHeight = value;
                NotifyOfPropertyChange(() => MaxSubNavMenuHeight);
            }
        }

        private async Task OnSelectedProjectChanged()
        {
            if (CanUseSession && SelectedProject?.Id != null) {
                var focusedProjectChangedEvent = new FocusedProjectChangedEvent((int)SelectedProject.Id!, SelectedProject.ProjectName);
                await _events.PublishOnUIThreadAsync(focusedProjectChangedEvent);
            }
        }

        private async Task RequestAddNewProjectDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.AddNewProjectDialog);
            await _events.PublishOnUIThreadAsync(requestShowDialogEvent);
        }

        private async Task RequestRenameSelectedProjectDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.RenameProjectDialog);
            await _events.PublishOnUIThreadAsync(requestShowDialogEvent);
        }

        private async Task RequestDeleteSelectedProjectDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.DeleteProjectDialog);
            await _events.PublishOnUIThreadAsync(requestShowDialogEvent);
        }

        internal void ClearSelection()
        {
            SelectedProject = null;
            LocalProjects = null;
            ProjectCount = 0;
        }

        protected override void LoadLocalProjectData()
        {
            if (_dataService.IsDataStateLoaded())
            {
                LocalProjects = new ObservableCollection<ProjectDisplayModel>(_dataService.GetDataStateProjects()!.OrderBy(x => x.OrderIndex).ToList());
                SubscribeToProjectPropertyChangedEvents(LocalProjects);

                ProjectCount = LocalProjects.Count;
                UpdateScrollHeight(AppWindowHeight);
            }
        }

        // saves updated project data to local data state on property change
        protected override async void OnExistingProjectPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (!CanUseSession) return;
            using var edit = _dataService.CaptureEdit(sender, e);
            await VerifyAuthAndRedirectIfExpired();
            if (!CanUseSession) return;

            string? changedProperty = e.PropertyName;
            ProjectDisplayModel senderProject = (ProjectDisplayModel)sender;
            //_logger.Info($"{senderProject.ProjectName}'s property {changedProperty} was changed.");

            if (!_dataService.IsProjectCurrentlyBeingUpdated(senderProject))
            {
                if (changedProperty!.Contains("Index") && !CanUpdateOrderingIndices) return;
                _dataService.AdmitEdit(edit);
                _dataService.UpdateProjectData(senderProject);
            }
        }

        protected override bool HandleDataStateChanged(string propertyName, IDataState dataState)
        {
            if (!dataRefreshTriggers.Contains(propertyName) || ActiveMainContentView != Utilities.ViewCatalog.MainContentView.Projects)
            {
                return false;
            }

            LoadAllLocalData();
            //_logger.Info("ProjectsSubNavMenuViewModel: returned true on HandleDataStateChanged!");
            return true;
        }

        // updates project listbox and containing scrollviewer height values dynamically
        protected override void UpdateScrollHeight(int appWindowHeight)
        {
            int fixedBaseSubMenuHeight = 110;
            int fixedTotalOtherWindowElementsHeight = 300;
            int requiredProjectListHeight = 36 * ProjectCount;
            MaxSubNavMenuHeight = requiredProjectListHeight + fixedBaseSubMenuHeight;

            if (appWindowHeight - fixedTotalOtherWindowElementsHeight < requiredProjectListHeight)
            {
                int difference = requiredProjectListHeight - (appWindowHeight - fixedTotalOtherWindowElementsHeight);
                ListBoxHeight = requiredProjectListHeight - difference;
            }
            else
            {
                ListBoxHeight = requiredProjectListHeight;
            }

            AppWindowHeight = appWindowHeight;
        }

    }
}
