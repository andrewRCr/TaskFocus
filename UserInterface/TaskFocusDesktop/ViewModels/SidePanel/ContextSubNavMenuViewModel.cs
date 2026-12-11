using Caliburn.Micro;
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
    public class ContextSubNavMenuViewModel : TaskViewModelBase, INotifyPropertyChanged
    {
        public ContextSubNavMenuViewModel(IEventAggregator events,
                                          IAppState appState,
                                          IWindowManager window,
                                          IDataState dataState,
                                          IDataService dataService,
                                          IDataHelper dataHelper) : base(events, appState, window, dataState, dataService, dataHelper)
        {
            AppWindowHeight = (int)appState.AppWindowHeight;
        }

        public RelayCommand SelectedContextChangedCommand => new RelayCommand(async execute => await OnSelectedContextChanged());
        public RelayCommand RequestAddNewContextDialogCommand => new RelayCommand(async execute => await RequestAddNewContextDialog());
        public RelayCommand RequestDeleteSelectedContextDialogCommand => new RelayCommand(async execute => await RequestDeleteSelectedContextDialog());
        public RelayCommand RequestRenameSelectedContextDialogCommand => new RelayCommand(async execute => await RequestRenameSelectedContextDialog());

        private CollectionDialogTarget? _menuTarget;

        private int _contextCount;
        public int ContextCount
        {
            get { return _contextCount; }
            set
            {
                _contextCount = value;
                NotifyOfPropertyChange(() => ContextCount);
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

        private async Task OnSelectedContextChanged()
        {

            if (CanUseSession && SelectedContext?.Id != null)
            {
                var focusedContextChangedEvent = new FocusedContextChangedEvent((int)SelectedContext.Id!, SelectedContext.ContextName);
                await _events.PublishOnUIThreadAsync(focusedContextChangedEvent);
            }
        }

        private async Task RequestAddNewContextDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.AddNewContextDialog);
            await _events.PublishOnUIThreadAsync(requestShowDialogEvent);
        }

        private async Task RequestRenameSelectedContextDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.RenameContextDialog, _menuTarget);
            await _events.PublishOnUIThreadAsync(requestShowDialogEvent);
        }

        private async Task RequestDeleteSelectedContextDialog()
        {
            var requestShowDialogEvent = new RequestShowDialogEvent(ViewCatalog.DialogView.DeleteContextDialog, _menuTarget);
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
            _menuTarget = ((ContextMenu)sender).PlacementTarget is ListBoxItem { DataContext: ContextDisplayModel row }
                ? new CollectionDialogTarget(row.ContextName, _dataService.CaptureCollectionTarget(row))
                : null;
        }

        internal void ClearSelection()
        {
            _menuTarget = null;
            SelectedContext = null;
            LocalContexts = null;
            ContextCount = 0;
        }

        protected override void LoadLocalContextData()
        {
            if (_dataService.IsDataStateLoaded())
            {
                LocalContexts = new ObservableCollection<ContextDisplayModel>(_dataService.GetDataStateContexts()!.OrderBy(x => x.OrderIndex).ToList());
                SubscribeToContextPropertyChangedEvents(LocalContexts);

                ContextCount = LocalContexts.Count;
                UpdateScrollHeight(AppWindowHeight);
            }
        }

        // saves updated context data to local data state on property change
        protected override async void OnExistingContextPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (!CanUseSession || (e.PropertyName == nameof(ContextDisplayModel.OrderIndex) && !OwnsOrderingChange(sender, e.PropertyName))) return;
            using var edit = _dataService.CaptureEdit(sender, e);
            await VerifyAuthAndRedirectIfExpired();
            if (!CanUseSession) return;

            ContextDisplayModel senderContext = (ContextDisplayModel)sender;

            if (!_dataService.IsContextCurrentlyBeingUpdated(senderContext))
            {
                _dataService.AdmitEdit(edit);
                _dataService.UpdateContextData(senderContext);
            }
        }

        protected override bool HandleDataStateChanged(string propertyName, IDataState dataState)
        {
            if (!dataRefreshTriggers.Contains(propertyName) || ActiveMainContentView != Utilities.ViewCatalog.MainContentView.Contexts)
            {
                return false;
            }

            LoadAllLocalData();
            //_logger.Info("ContextsSubNavMenuViewModel: returned true on HandleDataStateChanged!");
            return true;
        }

        // updates context listbox and containing scrollviewer height values dynamically
        protected override void UpdateScrollHeight(int appWindowHeight)
        {
            int fixedBaseSubMenuHeight = 110;
            int fixedTotalOtherWindowElementsHeight = 300;
            int requiredContextListHeight = 36 * ContextCount;
            MaxSubNavMenuHeight = requiredContextListHeight + fixedBaseSubMenuHeight;

            if (appWindowHeight - fixedTotalOtherWindowElementsHeight < requiredContextListHeight)
            {
                int difference = requiredContextListHeight - (appWindowHeight - fixedTotalOtherWindowElementsHeight);
                ListBoxHeight = requiredContextListHeight - difference;
            }
            else
            {
                ListBoxHeight = requiredContextListHeight;
            }

            AppWindowHeight = appWindowHeight;
        }
    }
}
