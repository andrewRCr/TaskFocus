using Caliburn.Micro;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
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

        private CollectionDialogTarget? _menuTarget;
        private int? _focusedProjectId;
        private bool _restoringSelection;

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
            if (!_restoringSelection && CanUseSession && SelectedProject is { Id: int id } project)
            {
                _focusedProjectId = id;
                await _events.PublishOnUIThreadAsync(new FocusedProjectChangedEvent(id, project.ProjectName));
            }
        }

        private async Task RequestAddNewProjectDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.AddNewProjectDialog);
            await _events.PublishOnUIThreadAsync(requestShowDialogEvent);
        }

        private async Task RequestRenameSelectedProjectDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.RenameProjectDialog, _menuTarget);
            await _events.PublishOnUIThreadAsync(requestShowDialogEvent);
        }

        private async Task RequestDeleteSelectedProjectDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.DeleteProjectDialog, _menuTarget);
            await _events.PublishOnUIThreadAsync(requestShowDialogEvent);
        }

        protected override void OnViewLoaded(object view)
        {
            base.OnViewLoaded(view);
            if (view is FrameworkElement element && element.TryFindResource("collectionEditContextMenu") is ContextMenu menu)
            {
                menu.Opened -= CaptureMenuTarget;
                menu.Opened += CaptureMenuTarget;
                // the clicked container can leave the tree while the menu is still open
                foreach (var item in menu.Items.OfType<MenuItem>())
                {
                    if (BindingOperations.GetBinding(item, MenuItem.CommandProperty)?.Path is { } path)
                        item.SetBinding(MenuItem.CommandProperty, new Binding { Path = path, Source = element });
                }
            }
        }

        private void CaptureMenuTarget(object sender, RoutedEventArgs e)
        {
            _menuTarget = ((ContextMenu)sender).PlacementTarget is ListBoxItem { DataContext: ProjectDisplayModel row }
                ? new CollectionDialogTarget(row.ProjectName, _dataService.CaptureCollectionTarget(row))
                : null;
        }

        internal void ClearSelection()
        {
            _menuTarget = null;
            _focusedProjectId = null;
            SelectedProject = null;
            LocalProjects = null;
            ProjectCount = 0;
        }

        protected override void LoadLocalProjectData()
        {
            if (_dataService.IsDataStateLoaded())
            {
                _restoringSelection = true;
                try
                {
                    LocalProjects = new ObservableCollection<ProjectDisplayModel>(_dataService.GetDataStateProjects()!.OrderBy(x => x.OrderIndex).ToList());
                    var restored = _focusedProjectId is int id ? LocalProjects.FirstOrDefault(row => row.Id == id) : null;
                    _focusedProjectId = restored?.Id;
                    SelectedProject = restored;
                }
                finally
                {
                    _restoringSelection = false;
                }

                ProjectCount = LocalProjects.Count;
                UpdateScrollHeight(AppWindowHeight);
            }
        }

        internal void SaveOrder(IEnumerable<(ICollectionDisplayModel, int)> changes)
        {
            if (CanUseSession) _dataService.SaveCollectionOrder(changes);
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
