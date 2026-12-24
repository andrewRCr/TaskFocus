using Caliburn.Micro;
using MaterialDesignThemes.Wpf;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TaskFocusDesktop.Commands;
using TaskFocusDesktop.EventModels;
using TaskFocusDesktop.Utilities;
using TaskFocusDesktop.ViewModels.Base;
using TaskFocusDesktop.ViewModels.Dialogs;
using TaskFocusDesktop.ViewModels.MainContent;
using TaskFocusDesktop.ViewModels.SidePanel;
using TaskFocusDesktop.ViewModels.TopPanel;
using TaskFocusDesktop.Views;
using TaskFocusUI.Library.API;
using TaskFocusUI.Library.Data.Services.Access;
using TaskFocusUI.Library.Data.Services.Synchronization;
using TaskFocusUI.Library.Data.State;
using TaskFocusUI.Library.Data.Utilities;
using TaskFocusUI.Library.Models;

namespace TaskFocusDesktop.ViewModels
{
    public class ShellViewModel : Conductor<object>.Collection.AllActive, 
                                  IHandle<AuthStatusChangedEvent>, 
                                  IHandle<SignInEndedEvent>,
                                  IHandle<RequestViewSwitchEvent>, 
                                  IHandle<RequestShowDialogEvent>, 
                                  IHandle<FocusedProjectChangedEvent>, 
                                  IHandle<FocusedContextChangedEvent>
    {
        private ILog _logger = LogManager.GetLog(typeof(ShellViewModel));
        private const string _dialogIdentifier = "ShellDialogHost";
        private int? _focusedProjectId;
        private int? _focusedContextId;
        private Task<bool>? _transition;
        private bool _signOutRequested;
        private AuthStatusChangedEvent? _accountChange;
        private DialogViewModelBase? _ownedDialog;
        private (CancellationToken Session, StatusInfoViewModel Dialog)? _collectionLossStatus;
        private SignInEndedEvent? _signInEnded;
        private bool _signInDue;
        private readonly ISavedSignIn _savedSignIn;
        private System.Action? _refreshSaveChoice;

        private IAPIHelper _apiHelper;
        private ILoggedInUserModel _loggedInUser;
        private IEventAggregator _events;
        protected IWindowManager _window;
        protected IDataService _dataService;
        protected IDataSyncService _dataSyncService;
        protected IDataHelper _dataHelper;
        protected IDataState _dataState;
        protected IAppState _appState;

        protected List<string> dataRefreshTriggers = new List<string> {
            nameof(EDataRefreshType.SyncStatus) };

        public ShellViewModel(IAPIHelper apiHelper,
                      ILoggedInUserModel loggedInUser,
                      IEventAggregator events,
                      IDataService dataService,
                      IDataSyncService dataSyncService,
                      IDataHelper dataHelper,
                      IDataState dataState,
                      IAppState appState,
                      ISavedSignIn savedSignIn)
        {
            _apiHelper = apiHelper;
            _loggedInUser = loggedInUser;
            _events = events;
            _dataService = dataService;
            _dataSyncService = dataSyncService;
            _dataHelper = dataHelper;
            _dataState = dataState;
            _appState = appState;
            _savedSignIn = savedSignIn;

            _events.SubscribeOnPublishedThread(this);
            _dataState.DataStateChanged += DataStateChanged;
            _dataSyncService.CollectionEditLost += ShowCollectionLoss;

            // top widget panel
            TopWidgetPanel = IsUserLoggedIn ? IoC.Get<AuthWidgetViewModel>() : IoC.Get<LoginWidgetViewModel>();
            ActivateItemAsync(TopWidgetPanel, new CancellationToken());

            // side menu panel
            SideMenuPanel = IoC.Get<NavMenuViewModel>();
            ActivateItemAsync(SideMenuPanel, new CancellationToken());

            // main content panel
            MainContentPanel = IsUserLoggedIn ? IoC.Get<InboxViewModel>() : IoC.Get<HomeViewModel>();
            ActivateItemAsync(MainContentPanel, new CancellationToken());

            // set current main content view enum to default
            ActiveMainContentView = IsUserLoggedIn ? ViewCatalog.MainContentView.Inbox : ViewCatalog.MainContentView.Home;

            UpdateMiniNavIconColor();
            UpdateSettingsMenuItemColor();
        }

        // app appearance props
        // ====================

        public double WindowMinimumWidth { get; set; } = 800;
        public double WindowMinimumHeight { get; set; } = 500;
        public bool Borderless { get => (ShellWindowState == WindowState.Maximized); }
        public int TitleBarHeight { get; set; } = 26;
        public GridLength TitleBarHeightGridLength { get => new GridLength(TitleBarHeight + ResizeBorder); }
        public int ResizeBorder { get; set; } = 6;
        public Thickness ResizeBorderThickness { get => new Thickness(ResizeBorder + OuterMarginSize); }
        public Thickness OuterMarginSizeThickness { get => new Thickness(OuterMarginSize); }
        public CornerRadius WindowCornerRadius { get => new CornerRadius(WindowRadius); }

        private WindowState _shellWindowState;
        public WindowState ShellWindowState
        {
            get => _shellWindowState;
            set 
            { 
                _shellWindowState = value;
                NotifyOfPropertyChange(() => ShellWindowState);
                NotifyOfPropertyChange(() => ResizeBorderThickness);
                NotifyOfPropertyChange(() => OuterMarginSize);
                NotifyOfPropertyChange(() => OuterMarginSizeThickness);
                NotifyOfPropertyChange(() => WindowRadius);
                NotifyOfPropertyChange(() => WindowCornerRadius);
                NotifyOfPropertyChange(() => WindowMaxRestoreIcon);
            }
        }

        // margin around window, to allow a drop shadow
        private int _outerMarginSize = 10;
        public int OuterMarginSize
        {
            get => Borderless ? 0 : _outerMarginSize;
            set => _outerMarginSize = value;
        }

        // radius of the edges of the window
        private int _windowRadius = 10;
        public int WindowRadius
        {
            get => Borderless ? 0 : _windowRadius;
            set => _windowRadius = value;
        }

        private SolidColorBrush _miniNavIconColor;
        public SolidColorBrush MiniNavIconColor
        {
            get => _miniNavIconColor;
            set 
            { 
                _miniNavIconColor = value;
                NotifyOfPropertyChange(() => MiniNavIconColor);
            }
        }

        private SolidColorBrush _settingsMenuItemColor;
        public SolidColorBrush SettingsMenuItemColor
        {
            get => _settingsMenuItemColor;
            set 
            { 
                _settingsMenuItemColor = value;
                NotifyOfPropertyChange(() => SettingsMenuItemColor);
            }
        }

        public string WindowMaxRestoreIcon
        {
            get  => ShellWindowState == WindowState.Maximized ? "WindowRestore" : "WindowMaximize";       
        }

        // app behavior props
        // ====================

        public bool IsUserLoggedIn
        {
            get => !string.IsNullOrWhiteSpace(_loggedInUser.Token);        
        }

        private bool _isMenuOpen = true;
        public bool IsMenuOpen
        {
            get => _isMenuOpen;
            set
            {
                _isMenuOpen = value;
                NotifyOfPropertyChange(() => IsMenuOpen);
                NotifyOfPropertyChange(() => ShowMenuPanel);
            }
        }

        public bool ShowMenuPanel => IsUserLoggedIn && IsMenuOpen;

        private Screen? _topWidgetPanel;
        public Screen? TopWidgetPanel
        {
            get => _topWidgetPanel;
            set
            {
                _topWidgetPanel = value;
                NotifyOfPropertyChange(() => TopWidgetPanel);
            }
        }

        private Screen? _sideMenuPanel;
        public Screen? SideMenuPanel
        {
            get => _sideMenuPanel;
            set
            {
                _sideMenuPanel = value;
                NotifyOfPropertyChange(() => SideMenuPanel);
            }
        }

        private Screen? _mainContentPanel;
        public Screen? MainContentPanel
        {
            get => _mainContentPanel;
            set
            {
                if (_mainContentPanel is TaskViewModelBase focusedView &&
                    (focusedView is ProjectsViewModel or ContextsViewModel) &&
                    !ReferenceEquals(_mainContentPanel, value))
                {
                    focusedView.StopWatchingTaskData();
                }
                _mainContentPanel = value;
                NotifyOfPropertyChange(() => MainContentPanel);
            }
        }

        private ViewCatalog.MainContentView _activeMainContentView;
        public ViewCatalog.MainContentView ActiveMainContentView
        {
            get => _activeMainContentView;
            set
            {
                _activeMainContentView = value;
                NotifyOfPropertyChange(() => ActiveMainContentView);
            }
        }

        private ViewCatalog.SidePanelView _activeSidePanelView;
        public ViewCatalog.SidePanelView ActiveSidePanelView
        {
            get => _activeSidePanelView;            
            set
            {
                _activeSidePanelView = value;
                NotifyOfPropertyChange(() => ActiveSidePanelView);
            }
        }

        private string _syncStatusStr = "Initializing...";
        public string SyncStatusStr
        {
            get => _syncStatusStr;
            set
            {
                _syncStatusStr = value;
                NotifyOfPropertyChange(() => SyncStatusStr);
                NotifyOfPropertyChange(() => CanSignInAgain);
            }
        }

        private SolidColorBrush _syncStatusColor;
        public SolidColorBrush SyncStatusColor
        {
            get => _syncStatusColor;
            set
            {
                _syncStatusColor = value;
                NotifyOfPropertyChange(() => SyncStatusColor);
            }
        }

        public ICommand MinimizeCommand => new RelayCommand(execute => ShellWindowState = WindowState.Minimized);
        public ICommand MaximizeCommand => new RelayCommand(execute => ShellWindowState ^= WindowState.Maximized);
        public ICommand CloseCommand => new RelayCommand(execute => ((Window)GetView()).Close());
        public ICommand ToggleMenuCommand => new RelayCommand(execute => IsMenuOpen = !IsMenuOpen);

        public ICommand SwitchToInboxViewCommand => new RelayCommand(async execute => await SwitchMainContentView(ViewCatalog.MainContentView.Inbox));
        public ICommand SwitchToTodayViewCommand => new RelayCommand(async execute => await SwitchMainContentView(ViewCatalog.MainContentView.Today));
        public ICommand SwitchToProjectsViewCommand => new RelayCommand(async execute => await ShowCollections(ViewCatalog.MainContentView.Projects, ViewCatalog.SidePanelView.ProjectSubNavMenu));
        public ICommand SwitchToContextsViewCommand => new RelayCommand(async execute => await ShowCollections(ViewCatalog.MainContentView.Contexts, ViewCatalog.SidePanelView.ContextSubNavMenu));
        public ICommand SwitchToCompletedViewCommand => new RelayCommand(async execute => await SwitchMainContentView(ViewCatalog.MainContentView.Completed));
        public ICommand SwitchToSettingsViewCommand => new RelayCommand(async execute => await SwitchMainContentView(ViewCatalog.MainContentView.Settings));

        public ICommand OpenNewTaskDialogCommand => new RelayCommand(async execute => await ShowDialog(ViewCatalog.DialogView.AddNewTaskDialog));
        public ICommand SignInAgainCommand => new RelayCommand(async execute =>
        {
            _signInDue = false; // opened by hand, so it needn't open by itself any more
            await ShowDialog(ViewCatalog.DialogView.SignInAgainDialog);
        });

        // app appearance methods
        // ====================

        private void AppWindow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            Window appWindow = (Window)GetView();
            double newHeight = appWindow.Height;

            _appState.AppWindowHeight = newHeight;
            _events.PublishOnUIThreadAsync(new AppWindowHeightChangedEvent(newHeight));
        }

        private void UpdateMiniNavIconColor()
        {
            string hexValue = IsUserLoggedIn ? "#ececf1" : "#9090a0"; // foreground main/tertiary
            MiniNavIconColor = (SolidColorBrush)new BrushConverter().ConvertFrom(hexValue)!;
        }

        private void UpdateSettingsMenuItemColor()
        {
            string hexValue = ActiveMainContentView == ViewCatalog.MainContentView.Settings ? "#aba2f7" : "#ececf1"; // foreground highlight/main
            SettingsMenuItemColor = (SolidColorBrush)new BrushConverter().ConvertFrom(hexValue)!;
        }

        private void UpdateSyncStatusColor()
        {
            string hexValue = SyncStatusStr == "Synchronized" ? "#aba2f7" : "#ececf1"; // foreground highlight/main
            SyncStatusColor = (SolidColorBrush)new BrushConverter().ConvertFrom(hexValue)!;
        }

        private string GetSyncStatusString()
        {
            if (IsSignInEnded) return "Signed out";
            string statusStr = "?";
            switch (_dataService.GetCurrentSyncStatus())
            {
                case (ESyncStatus.Initializing):
                    statusStr = "Initializing...";
                    break;

                case (ESyncStatus.Synchronized):
                    statusStr = "Synchronized";
                    break;

                case (ESyncStatus.SyncInProgress):
                    statusStr = "Syncing...";
                    break;

                case ESyncStatus.SyncFailed:
                    statusStr = "Sync failed";
                    break;
            }

            return statusStr;
        }

        // app behavior methods
        // ====================

        private void DataStateChanged(String propertyName, IDataState dataState)
        {
            bool changesOccured = HandleDataStateChanged(propertyName, dataState);
            if (changesOccured)
            {
                //_logger.Info($"ShellViewModel: returned true on HandleDataStateChanged. changed property causing True return: {propertyName}");
            }
        }

        // on state refresh, check for a requested post-sync action and fire event to fulfill if needed
        protected bool HandleDataStateChanged(string propertyName, IDataState dataState)
        {
            if (propertyName == nameof(EDataRefreshType.Projects) && _focusedProjectId is int projectId &&
                _dataService.GetDataStateProjects()?.Exists(x => x.Id == projectId) == false)
            {
                _focusedProjectId = null;
            }
            if (propertyName == nameof(EDataRefreshType.Contexts) && _focusedContextId is int contextId &&
                _dataService.GetDataStateContexts()?.Exists(x => x.Id == contextId) == false)
            {
                _focusedContextId = null;
            }

            if (!dataRefreshTriggers.Contains(propertyName)) return false;
            if (_transition == null) SyncStatusStr = GetSyncStatusString();
            UpdateSyncStatusColor();

            return true;
        }

        protected override void OnViewLoaded(object view)
        {
            base.OnViewLoaded(view);
            Window appWindow = (Window)GetView();
            _appState.AppWindowHeight = appWindow.Height;
            appWindow.SizeChanged += AppWindow_SizeChanged;
        }

        // AuthStatusChangedEvent handler
        public async Task HandleAsync(AuthStatusChangedEvent message, CancellationToken cancellationToken)
        {
            if (message.Session.IsCancellationRequested) return;
            if (message.NewAuthStatus)
            {
                if (_transition == null) await HandleLogIn();
                return;
            }

            if (!IsUserLoggedIn) return;
            _signOutRequested = true;
            if (message.RequiresLogin)
            {
                _accountChange = message;
                _refreshSaveChoice?.Invoke();
            }
            await StartTransition(signOutFirst: true);
        }

        public bool CanEditContent => _transition == null;

        private bool IsSignInEnded => _signInEnded?.Session == _dataService.SessionToken;

        // an ended demo can't be signed in to again
        public bool CanSignInAgain => IsSignInEnded && _transition == null && !DemoAccount.IsDemo(_loggedInUser.Id);

        public Task HandleAsync(SignInEndedEvent message, CancellationToken cancellationToken)
        {
            _signInEnded = message;
            _signInDue = true;
            HandleDataStateChanged(nameof(EDataRefreshType.SyncStatus), _dataState);
            ShowSignInWhenFree();
            return Task.CompletedTask;
        }

        // a leave, a dialog or a message that is open, and typing, come first, and each calls this again once it is over.
        // background priority lets a dialog finish closing, which gives the keyboard back to the window.
        private void ShowSignInWhenFree() => _ = Application.Current.Dispatcher.InvokeAsync(async () =>
        {
            if (!_signInDue || _transition != null || _ownedDialog != null || _collectionLossStatus != null) return;
            // the dialog takes the keyboard, which would end an entry part-way: 4 of 45 days, say, and 4 would be saved
            if (TypedText.BoxWithTyping(GetView()) is { } box)
            {
                box.LostFocus -= TypingEnded;
                box.LostFocus += TypingEnded;
                return;
            }
            _signInDue = false;
            if (!IsSignInEnded) return;
            if (!CanSignInAgain)
            {
                ShowSessionStatus(_dataService.SessionToken, "The demo has ended.", signInEnded: true);
                return;
            }
            await ShowDialog(ViewCatalog.DialogView.SignInAgainDialog);
        }, DispatcherPriority.Background);

        private void TypingEnded(object sender, RoutedEventArgs e)
        {
            ((UIElement)sender).LostFocus -= TypingEnded;
            ShowSignInWhenFree();
        }

        private async Task<SignInAgainResult> SignInAgainAsync(string email, string password, Func<bool> isWanted)
        {
            if (_signInEnded is not { } ended) return SignInAgainResult.Abandoned;
            var result = await ended.SignInAgain(email, password, isWanted);
            if (result == SignInAgainResult.SignedIn && _signInEnded == ended)
            {
                _signInEnded = null;
                HandleDataStateChanged(nameof(EDataRefreshType.SyncStatus), _dataState);
                _dataService.InvokeSyncRequest($"{this.ToString()}: {nameof(SignInAgainAsync)}");
            }
            return result;
        }

        internal Task<bool> RequestCloseAsync() => StartTransition(signOutFirst: false);

        internal void EndSessionForClose()
        {
            _apiHelper.LogOutUser();
            _dataService.ResetDataStateOnLogout();
        }

        private void ShowCollectionLoss(CancellationToken session, string message) =>
            ShowSessionStatus(session, message, signInEnded: false);

        private void ShowSessionStatus(CancellationToken session, string message, bool signInEnded)
        {
            bool finalSave = !signInEnded && _transition != null && _dataSyncService.FinalCollectionLoss != null;
            var dispatcher = Application.Current.Dispatcher;
            _ = dispatcher.InvokeAsync(async () =>
            {
                if (signInEnded)
                    while (_transition is { } leaving)
                        if (await leaving) return;
                if (session.IsCancellationRequested) return;
                if (finalSave)
                {
                    _refreshSaveChoice?.Invoke();
                    return;
                }
                var title = signInEnded ? "Signed out" : "Edit couldn't be saved";
                if (!signInEnded && _collectionLossStatus is { } open && open.Session == session)
                {
                    open.Dialog.UpdateMessage(title, open.Dialog.Message + Environment.NewLine + message);
                    return;
                }
                var status = new StatusInfoViewModel();
                status.UpdateMessage(title, message);
                if (!signInEnded) _collectionLossStatus = (session, status);
                using var dismiss = session.Register(() => dispatcher.InvokeAsync(status.Close));
                try { await PresentStatusAsync(status); }
                catch (Exception error) { _logger.Error(error); }
                finally
                {
                    if (_collectionLossStatus?.Dialog == status) _collectionLossStatus = null;
                    ShowSignInWhenFree();
                }
            });
        }

        internal virtual Task PresentStatusAsync(StatusInfoViewModel status) =>
            IoC.Get<IWindowManager>().ShowDialogAsync(status);

        private Task<bool> StartTransition(bool signOutFirst)
        {
            if (_transition != null) return _transition;
            var completion = new TaskCompletionSource<bool>();
            _transition = completion.Task;
            _ = RunTransitionAsync(completion, signOutFirst);
            return completion.Task;
        }

        private async Task RunTransitionAsync(TaskCompletionSource<bool> completion, bool signOutFirst)
        {
            bool accepted = false;
            try
            {
                TypedText.Commit(GetView());
                Keyboard.ClearFocus();
                NotifyOfPropertyChange(() => CanEditContent);
                _ownedDialog?.Dismiss();
                if (DialogHost.GetDialogSession(_dialogIdentifier) is { } existingDialog)
                    existingDialog.Close();

                if (IsUserLoggedIn)
                {
                    SyncStatusStr = "Saving your changes...";
                    accepted = await SaveWithChoiceAsync(signOutFirst);
                }
                else
                    accepted = true;

                if ((accepted || _accountChange != null) && _signOutRequested)
                {
                    await CommitSignOutAsync();
                    accepted = true;
                }
            }
            catch (Exception error)
            {
                _logger.Error(error);
            }
            finally
            {
                _refreshSaveChoice = null;
                _signOutRequested = false;
                _accountChange = null;
                _transition = null;
                NotifyOfPropertyChange(() => CanEditContent);
                SyncStatusStr = GetSyncStatusString();
                UpdateSyncStatusColor();
                if (!accepted) ShowSignInWhenFree();
                completion.SetResult(accepted);
            }
        }

        private async Task<bool> SaveWithChoiceAsync(bool signOutFirst)
        {
            var message = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 520 };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var content = new StackPanel { Margin = new Thickness(24), MinWidth = 300 };
            content.Children.Add(message);
            content.Children.Add(buttons);

            var choice = new TaskCompletionSource<bool>();
            DialogSession? session = null;
            bool canClose = false;
            Task<object?>? dialog = null;
            try
            {
                return await _dataSyncService.SaveBeforeLeavingAsync(() =>
                {
                    _refreshSaveChoice = ShowChoice;
                    ShowChoice();
                    dialog = DialogHost.Show(content, _dialogIdentifier,
                        (_, args) => session = args.Session,
                        (_, args) => { if (!canClose) args.Cancel(); });
                    return choice.Task;
                });
            }
            finally
            {
                canClose = true;
                session?.Close();
                if (dialog != null) await dialog;
            }

            void ShowChoice()
            {
                buttons.Children.Clear();
                message.Text = _dataSyncService.FinalCollectionLoss ?? (_accountChange != null
                    ? "Your latest changes couldn't be saved." : "Your latest changes haven't been saved.");
                if (_accountChange != null)
                {
                    AddChoice("Continue", true);
                }
                else
                {
                    AddChoice(signOutFirst ? "Stay signed in" : "Stay open", false);
                    AddChoice(signOutFirst ? "Sign out anyway" : "Close anyway", true);
                }
            }

            void AddChoice(string label, bool leave)
            {
                var button = new Button { Content = label, Margin = new Thickness(8, 16, 0, 0) };
                button.Click += (_, _) => choice.TrySetResult(leave);
                buttons.Children.Add(button);
            }
        }

        private async Task CommitSignOutAsync()
        {
            var oldViews = Items.OfType<Screen>().ToList();
            foreach (var view in oldViews)
            {
                if (view is TaskViewModelBase taskView) taskView.StopWatchingTaskData();
                if (view is ProjectSubNavMenuViewModel projects) projects.ClearSelection();
                if (view is ContextSubNavMenuViewModel contexts) contexts.ClearSelection();
                if (view is ViewModelBase) _events.Unsubscribe(view);
            }

            _apiHelper.LogOutUser();
            _appState.IsAuthenticated = false;
            _appState.ShouldAutoLogin = false;
            _savedSignIn.Forget();
            _focusedProjectId = null;
            _focusedContextId = null;
            _dataService.ResetDataStateOnLogout();
            NotifyOfPropertyChange(() => IsUserLoggedIn);
            IsMenuOpen = true;
            UpdateMiniNavIconColor();

            foreach (var view in oldViews)
                await DeactivateItemAsync(view, true, CancellationToken.None);

            TopWidgetPanel = IoC.Get<LoginWidgetViewModel>();
            SideMenuPanel = IoC.Get<NavMenuViewModel>();
            MainContentPanel = IoC.Get<HomeViewModel>();
            await ActivateItemAsync(TopWidgetPanel, CancellationToken.None);
            await ActivateItemAsync(SideMenuPanel, CancellationToken.None);
            await ActivateItemAsync(MainContentPanel, CancellationToken.None);
            ActiveSidePanelView = ViewCatalog.SidePanelView.NavMenu;
            ActiveMainContentView = ViewCatalog.MainContentView.Home;
            _appState.NavMenuSelection = 0;
            UpdateSettingsMenuItemColor();

            if (_accountChange?.UpdatedEmail is string email)
            {
                _appState.AlertMessage = "Check your email for a link to confirm your updated address.";
                await _events.PublishOnUIThreadAsync(new UnconfirmedUpdatedEmailNotifyEvent(email));
            }
            else if (_accountChange?.PasswordUpdated == true)
                await _events.PublishOnUIThreadAsync(new PasswordUpdatedNotifyEvent());
        }

        public async Task HandleLogIn()
        {
            NotifyOfPropertyChange(() => IsUserLoggedIn);
            NotifyOfPropertyChange(() => ShowMenuPanel);
            _appState.IsAuthenticated = true;
            UpdateMiniNavIconColor();

            // if DataState has no remote data loaded, load it
            if (!_dataService.IsDataStateLoaded())
            {
                _dataService.InvokeSyncRequest($"{this.ToString()}: {nameof(HandleLogIn)}");
            }

            GetSyncStatusString();
            UpdateSyncStatusColor();

            TopWidgetPanel = IoC.Get<AuthWidgetViewModel>();
            await ActivateItemAsync(TopWidgetPanel, new CancellationToken());

            MainContentPanel = IoC.Get<InboxViewModel>();
            await ActivateItemAsync(MainContentPanel, new CancellationToken());
            ActiveMainContentView = ViewCatalog.MainContentView.Inbox;
            _appState.NavMenuSelection = 1;
        }

        // user-invoked manual sync request
        public void ManualSync()
        {
            _dataService.InvokeSyncRequest($"{this.ToString()}: {nameof(ManualSync)}");
        }

        // RequestViewSwitchEvent handler
        public async Task HandleAsync(RequestViewSwitchEvent message, CancellationToken cancellationToken)
        {
            if (_transition != null) return;
            switch (message.RequestedContentPanel)
            {
                case ViewCatalog.ContentPanel.MainContent:
                    await SwitchMainContentView(message.RequestedMainContentView);
                    break;

                case ViewCatalog.ContentPanel.SidePanel:
                    await SwitchSidePanelView(message.RequestedSidePanelView);
                    break;

                case ViewCatalog.ContentPanel.TopPanel:
                    break;
            }
        }

        // a closed menu's icon brings the list back; switching the page again would drop the picked project or context
        private async Task ShowCollections(ViewCatalog.MainContentView page, ViewCatalog.SidePanelView list)
        {
            if (!IsMenuOpen && ActiveMainContentView == page && ActiveSidePanelView == list) IsMenuOpen = true;
            else await SwitchMainContentView(page);
        }

        public async Task SwitchMainContentView(ViewCatalog.MainContentView requestedMainContentView)
        {
            // while the page still listens: a menu leaves the box focused, and the page goes without it ever being left
            TypedText.Commit(GetView());

            switch (requestedMainContentView)
            {
                case ViewCatalog.MainContentView.Home:
                    MainContentPanel = IoC.Get<HomeViewModel>();
                    break;
                case ViewCatalog.MainContentView.Inbox:
                    MainContentPanel = IoC.Get<InboxViewModel>();
                    break;
                case ViewCatalog.MainContentView.Today:
                    MainContentPanel = IoC.Get<TodayViewModel>();
                    break;
                case ViewCatalog.MainContentView.Projects:
                    MainContentPanel = IoC.Get<ProjectsViewModel>();
                    break;
                case ViewCatalog.MainContentView.Contexts:
                    MainContentPanel = IoC.Get<ContextsViewModel>();
                    break;
                case ViewCatalog.MainContentView.Completed:
                    MainContentPanel = IoC.Get<CompletedViewModel>();
                    break;
                case ViewCatalog.MainContentView.Settings:
                    MainContentPanel = IoC.Get<SettingsViewModel>();
                    break;
                default:
                    MainContentPanel = IoC.Get<HomeViewModel>();
                    break;
            }

            // these pages show what is picked from the menu's list
            if (requestedMainContentView is ViewCatalog.MainContentView.Projects or ViewCatalog.MainContentView.Contexts) IsMenuOpen = true;

            // activate appropriate side panel view first so it can consume ViewSwitchedEvent
            if (requestedMainContentView == ViewCatalog.MainContentView.Projects)
            {
                await SwitchSidePanelView(ViewCatalog.SidePanelView.ProjectSubNavMenu);
            }
            else if (requestedMainContentView == ViewCatalog.MainContentView.Contexts)
            {
                await SwitchSidePanelView(ViewCatalog.SidePanelView.ContextSubNavMenu);
            }
            else if (ActiveSidePanelView != ViewCatalog.SidePanelView.NavMenu)
            {
                await SwitchSidePanelView(ViewCatalog.SidePanelView.NavMenu);
            }

            await ActivateItemAsync(MainContentPanel, new CancellationToken());
            ActiveMainContentView = requestedMainContentView;

            // notify other views
            var switchedEvent = new ViewSwitchedEvent(ViewCatalog.ContentPanel.MainContent, ActiveMainContentView);
            await _events.PublishOnUIThreadAsync(switchedEvent);

            // handle settings menu item (as it exists outside NavMenu)
            UpdateSettingsMenuItemColor();
        }

        public async Task SwitchSidePanelView(ViewCatalog.SidePanelView requestedSidePanelView)
        {
            // clear UI collection focus record, for NewTask dialogs
            _focusedProjectId = null;
            _focusedContextId = null;

            switch (requestedSidePanelView)
            {
                case ViewCatalog.SidePanelView.NavMenu:
                    SideMenuPanel = IoC.Get<NavMenuViewModel>();
                    break;
                case ViewCatalog.SidePanelView.ProjectSubNavMenu:
                    SideMenuPanel = IoC.Get<ProjectSubNavMenuViewModel>();
                    break;
                case ViewCatalog.SidePanelView.ContextSubNavMenu:
                    SideMenuPanel = IoC.Get<ContextSubNavMenuViewModel>();
                    break;
                default:
                    SideMenuPanel = IoC.Get<NavMenuViewModel>();
                    break;
            }

            await ActivateItemAsync(SideMenuPanel, new CancellationToken());
            ActiveSidePanelView = requestedSidePanelView;

            // notify other views
            var switchedEvent = new ViewSwitchedEvent(ViewCatalog.ContentPanel.SidePanel, ActiveSidePanelView);
            await _events.PublishOnUIThreadAsync(switchedEvent);
        }

        // RequestShowDialogEvent handler
        public async Task HandleAsync(RequestShowDialogEvent message, CancellationToken cancellationToken)
        {
            await ShowDialog(message.RequestedDialogView, message.CollectionTarget);
        }

        public Task ShowDialog(ViewCatalog.DialogView requestedDialogView) => ShowDialog(requestedDialogView, null);

        private async Task ShowDialog(ViewCatalog.DialogView requestedDialogView, CollectionDialogTarget? collectionTarget)
        {
            if (_transition != null || !IsUserLoggedIn ||
                DialogHost.IsDialogOpen(_dialogIdentifier)) return;

            bool dataReady = requestedDialogView switch
            {
                ViewCatalog.DialogView.ChangePasswordDialog or ViewCatalog.DialogView.AddNewTaskDialog or
                    ViewCatalog.DialogView.AddNewProjectDialog or ViewCatalog.DialogView.AddNewContextDialog => true,
                ViewCatalog.DialogView.SignInAgainDialog => CanSignInAgain,
                ViewCatalog.DialogView.UpdateEmailDialog => _dataService.GetDataStateCurrentUser() != null,
                ViewCatalog.DialogView.RenameProjectDialog or ViewCatalog.DialogView.DeleteProjectDialog =>
                    _dataService.GetDataStateProjects() != null && _dataService.GetDataStateTasks() != null,
                ViewCatalog.DialogView.RenameContextDialog or ViewCatalog.DialogView.DeleteContextDialog =>
                    _dataService.GetDataStateContexts() != null && _dataService.GetDataStateTasks() != null,
                _ => false
            };
            if (!dataReady) return;

            object? dialogVM = null;
            IWindowManager dummyWindow = new WindowManager();
            object? extendedDialogVM = null;

            var focusedProject = _focusedProjectId is int focusedProjectId
                ? _dataService.GetDataStateProjects()?.Find(x => x.Id == focusedProjectId)
                : null;
            var focusedContext = _focusedContextId is int focusedContextId
                ? _dataService.GetDataStateContexts()?.Find(x => x.Id == focusedContextId)
                : null;

            switch (requestedDialogView)
            {
                case ViewCatalog.DialogView.AddNewProjectDialog:
                    dialogVM = new NewProjectDialogViewModel(_events, _appState, dummyWindow, _dataState, _dataService, _dataHelper);
                    break;

                case ViewCatalog.DialogView.AddNewContextDialog:
                    dialogVM = new NewContextDialogViewModel(_events, _appState, dummyWindow, _dataState, _dataService, _dataHelper);
                    break;

                case ViewCatalog.DialogView.AddNewTaskDialog:
                    extendedDialogVM = new NewTaskDialogViewModel(
                        _events, _appState, dummyWindow, _dataState, _dataService, _dataHelper, focusedProject?.ProjectName, focusedContext?.ContextName);
                    break;

                case ViewCatalog.DialogView.RenameProjectDialog or ViewCatalog.DialogView.DeleteProjectDialog or
                     ViewCatalog.DialogView.RenameContextDialog or ViewCatalog.DialogView.DeleteContextDialog
                    when collectionTarget != null:
                    bool isProject = requestedDialogView is ViewCatalog.DialogView.RenameProjectDialog or ViewCatalog.DialogView.DeleteProjectDialog;
                    extendedDialogVM = requestedDialogView is ViewCatalog.DialogView.RenameProjectDialog or ViewCatalog.DialogView.RenameContextDialog
                        ? new RenameCollectionDialogViewModel(_events, _appState, dummyWindow, _dataState, _dataService,
                            _dataHelper, isProject, collectionTarget.Resolve, collectionTarget.Name)
                        : new DeleteCollectionDialogViewModel(_events, _appState, dummyWindow, _dataState, _dataService,
                            _dataHelper, isProject, collectionTarget.Resolve, collectionTarget.Name);
                    break;

                case ViewCatalog.DialogView.UpdateEmailDialog:
                    dialogVM = new UpdateEmailDialogViewModel(
                        _events, _appState, dummyWindow, _dataState, _dataService, _dataHelper, _loggedInUser);
                    break;

                case ViewCatalog.DialogView.ChangePasswordDialog:
                   extendedDialogVM = new ChangePasswordDialogViewModel(
                        _events, _appState, dummyWindow, _dataState, _dataService, _dataHelper, _loggedInUser);
                    break;

                case ViewCatalog.DialogView.SignInAgainDialog:
                    extendedDialogVM = new SignInAgainDialogViewModel(
                        _events, _appState, dummyWindow, _dataState, _dataService, _dataHelper, _loggedInUser.Email, SignInAgainAsync);
                    break;

                default:
                    break;
            }

            var owned = (DialogViewModelBase?)(dialogVM ?? extendedDialogVM);
            if (owned == null) return;
            _ownedDialog = owned;
            try
            {
                await PresentDialog(owned, bindView: dialogVM == null);
            }
            finally
            {
                owned.Dismiss();
                if (ReferenceEquals(_ownedDialog, owned)) _ownedDialog = null;
                ShowSignInWhenFree();
            }
        }

        internal virtual Task PresentDialog(DialogViewModelBase dialog, bool bindView)
        {
            if (!bindView) return DialogHost.Show(dialog, _dialogIdentifier);
            UIElement view = ViewLocator.LocateForModel(dialog, null, null);
            ViewModelBinder.Bind(dialog, view, null);
            return DialogHost.Show(view, _dialogIdentifier);
        }

        // FocusedProjectChangedEvent handler
        public Task HandleAsync(FocusedProjectChangedEvent message, CancellationToken cancellationToken)
        {
            if (_transition == null && IsUserLoggedIn) _focusedProjectId = message.NewFocusedProjectId;
            return Task.CompletedTask;
        }

        // FocusedContextChangedEvent handler
        public Task HandleAsync(FocusedContextChangedEvent message, CancellationToken cancellationToken)
        {
            if (_transition == null && IsUserLoggedIn) _focusedContextId = message.NewFocusedContextId;
            return Task.CompletedTask;
        }
    }
}
