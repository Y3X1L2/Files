// Copyright (c) Files Community
// Licensed under the MIT License.

using CommunityToolkit.WinUI;
using Files.App.Actions;
using Files.App.Controls;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System.Collections.Specialized;
using System.Runtime.InteropServices;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.UI.Input;
using Windows.Win32;
using Windows.Win32.Foundation;
using WinRT;
using GridSplitter = Files.App.Controls.GridSplitter;
using VirtualKey = Windows.System.VirtualKey;

namespace Files.App.Views
{
	public sealed partial class MainPage : Page
	{
		private IGeneralSettingsService generalSettingsService { get; } = Ioc.Default.GetRequiredService<IGeneralSettingsService>();
		private readonly IContentPageContext ContentPageContext = Ioc.Default.GetRequiredService<IContentPageContext>();
		public IUserSettingsService UserSettingsService { get; }
		private readonly IWindowContext WindowContext = Ioc.Default.GetRequiredService<IWindowContext>();
		private readonly ICommandManager Commands = Ioc.Default.GetRequiredService<ICommandManager>();
		public SidebarViewModel SidebarAdaptiveViewModel { get; }
		public MainPageViewModel ViewModel { get; }

		private const int HTCAPTION = 2;

		private bool keyReleased = true;

		private DispatcherQueueTimer _updateDateDisplayTimer;
		private WindowMessageMonitor? _titleBarMessageMonitor;

		private const int MountedTabLimit = 16;
		private readonly LinkedList<TabBarItem> _mountedTabs = new();
		private TabBarItem? _visibleTab;
		private readonly Dictionary<TabBarItem, double> _sidebarScrollByTab = new();
		private TabBarItem? _previousSidebarTab;
		private Files.App.UserControls.InfoPane? _lastInfoPaneInstance;
		private string? _lastInfoPaneVisualState;
		private double _lastVerticalSizePx = double.NaN;
		private double _lastHorizontalSizePx = double.NaN;
		private double _lastInfoPaneRootWidth = double.NaN;
		private double _lastInfoPaneRootHeight = double.NaN;

		[DynamicWindowsRuntimeCast(typeof(MenuFlyout))]
		public MainPage()
		{
			InitializeComponent();

			// Dependency Injection
			UserSettingsService = Ioc.Default.GetRequiredService<IUserSettingsService>();
			SidebarAdaptiveViewModel = Ioc.Default.GetRequiredService<SidebarViewModel>();
			SidebarAdaptiveViewModel.PaneFlyout = (MenuFlyout)Resources["SidebarContextMenu"];
			ViewModel = Ioc.Default.GetRequiredService<MainPageViewModel>();

			if (AppLanguageHelper.IsPreferredLanguageRtl)
			{
				Win32Helper.EnableRtlLayout(MainWindow.Instance.WindowHandle);
				FlowDirection = FlowDirection.RightToLeft;
			}

			ViewModel.PropertyChanged += ViewModel_PropertyChanged;
			Loaded += (_, _) =>
			{
				MainPageViewModel.AppInstances.CollectionChanged += AppInstances_CollectionChanged;
				ShowTabContent(ViewModel.SelectedTabItem);
			};
			Unloaded += (_, _) => MainPageViewModel.AppInstances.CollectionChanged -= AppInstances_CollectionChanged;
			UserSettingsService.OnSettingChangedEvent += UserSettingsService_OnSettingChangedEvent;
			ContentPageContext.PropertyChanged += ContentPageContext_PropertyChanged;

			_updateDateDisplayTimer = DispatcherQueue.CreateTimer();
			_updateDateDisplayTimer.Interval = TimeSpan.FromSeconds(1);
			_updateDateDisplayTimer.Tick += UpdateDateDisplayTimer_Tick;
			App.AppModel.PropertyChanged += AppModel_PropertyChanged;

			ApplySidebarWidthState();

			// Realize the navigation controls before the first measure pass.
			FindName(nameof(InnerNavigationToolbar));
			FindName(nameof(TabControl));
			FindName(nameof(NavToolbar));
		}

		private void NumberedTabKeyboardAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs e)
		{
			var command = ViewModel.NavigateToNumberedTabKeyboardAcceleratorCommand;
			if (command.CanExecute(e))
				command.Execute(e);
		}

		private async Task AppRunningAsAdminPromptAsync()
		{
			var runningAsAdminPrompt = new ContentDialog
			{
				Title = Strings.FilesRunningAsAdmin.ToLocalized(),
				Content = Strings.FilesRunningAsAdminContent.ToLocalized(),
				PrimaryButtonText = "Ok".ToLocalized(),
				SecondaryButtonText = Strings.DontShowAgain.ToLocalized()
			};

			var result = await SetContentDialogRoot(runningAsAdminPrompt).TryShowAsync();

			if (result == ContentDialogResult.Secondary)
				UserSettingsService.ApplicationSettingsService.ShowRunningAsAdminPrompt = false;
		}

		// WINUI3
		private ContentDialog SetContentDialogRoot(ContentDialog contentDialog)
		{
			if (ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 8))
				contentDialog.XamlRoot = MainWindow.Instance.Content.XamlRoot;

			return contentDialog;
		}

		private void UserSettingsService_OnSettingChangedEvent(object? sender, SettingChangedEventArgs e)
		{
			switch (e.SettingName)
			{
				case nameof(IInfoPaneSettingsService.IsInfoPaneEnabled):
					LoadPaneChanged();
					break;
				case nameof(IAppearanceSettingsService.SidebarWidth):
					ApplySidebarWidthState();
					break;
			}
		}

		private void HorizontalMultitaskingControl_Loaded(object sender, RoutedEventArgs e)
		{
			TabControl.DragArea.SizeChanged += (_, _) => MainWindow.Instance.RaiseSetTitleBarDragRegion(SetTitleBarDragRegion);
			TabControl.SizeChanged += (_, _) => MainWindow.Instance.RaiseSetTitleBarDragRegion(SetTitleBarDragRegion);
			if (ViewModel.MultitaskingControl is not TabBar)
			{
				ViewModel.MultitaskingControl = TabControl;
				ViewModel.MultitaskingControls.Add(TabControl);
				ViewModel.MultitaskingControl.CurrentInstanceChanged += MultitaskingControl_CurrentInstanceChanged;
			}
		}

		private int SetTitleBarDragRegion(InputNonClientPointerSource source, SizeInt32 size, double scaleFactor, Func<UIElement, RectInt32?, RectInt32> getScaledRect)
		{
			if (TabControl is null)
				return -1;

			var height = (int)TabControl.ActualHeight;
			source.SetRegionRects(NonClientRegionKind.Passthrough, [getScaledRect(this, new RectInt32(0, 0, (int)(TabControl.ActualWidth + TabControl.Margin.Left - TabControl.DragArea.ActualWidth), height))]);
			AttachTitleBarMessageMonitor();
			return height;
		}

		// Caption regions live in a dedicated child window
		private void AttachTitleBarMessageMonitor()
		{
			if (_titleBarMessageMonitor is not null)
				return;

			var titleBarHwnd = PInvoke.FindWindowEx(new(MainWindow.Instance.WindowHandle), HWND.Null, "InputNonClientPointerSource", null);
			if (titleBarHwnd.IsNull)
				return;

			_titleBarMessageMonitor = new WindowMessageMonitor(titleBarHwnd);
			_titleBarMessageMonitor.WindowMessageReceived += TitleBar_WindowMessageReceived;
		}

		private void TitleBar_WindowMessageReceived(object? sender, WindowMessageEventArgs e)
		{
			if (e.Message.MessageId is not (PInvoke.WM_NCMBUTTONDOWN or PInvoke.WM_NCMBUTTONDBLCLK) ||
				(int)e.Message.WParam != HTCAPTION || TabControl is null)
				return;

			// Deferred because this runs inside the window procedure
			DispatcherQueue.TryEnqueue(async () => await Commands.NewTab.ExecuteAsync());

			e.Result = 0;
			e.Handled = true;
		}

		public void TabItemContent_ContentChanged(object? sender, TabBarItemParameter e)
		{
			// Save navigation in background tabs without refreshing the active tab's controls.
			DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, AppLifecycleHelper.SaveSessionTabs);
			if (SidebarAdaptiveViewModel.PaneHolder is null || !ReferenceEquals(sender, SidebarAdaptiveViewModel.PaneHolder))
				return;

			var paneArgs = e.NavigationParameter as PaneNavigationArguments;
			SidebarAdaptiveViewModel.UpdateSidebarSelectedItemFromArgs(SidebarAdaptiveViewModel.PaneHolder.IsLeftPaneActive ?
				paneArgs?.LeftPaneNavPathParam : paneArgs?.RightPaneNavPathParam);

			LoadPaneChanged();
			UpdateNavToolbarProperties();
		}


		public void MultitaskingControl_CurrentInstanceChanged(object? sender, CurrentInstanceChangedEventArgs e)
		{
			if (SidebarAdaptiveViewModel.PaneHolder is { } previous)
				previous.PropertyChanged -= PaneHolder_PropertyChanged;

			var current = e.CurrentInstance as IShellPanesPage;
			SidebarAdaptiveViewModel.PaneHolder = current;
			if (current is not null)
				current.PropertyChanged += PaneHolder_PropertyChanged;

			var paneArgs = e.CurrentInstance?.TabBarItemParameter?.NavigationParameter as PaneNavigationArguments;
			SidebarAdaptiveViewModel.NotifyInstanceRelatedPropertiesChanged(current?.IsLeftPaneActive == true
				? paneArgs?.LeftPaneNavPathParam
				: paneArgs?.RightPaneNavPathParam);
			if (current?.ActivePaneOrColumn?.SlimContentPage?.StatusBarViewModel is { } statusBar)
				statusBar.ShowLocals = true;

			UpdateNavToolbarProperties();
			LoadPaneChanged();

			if (e.CurrentInstance is not null)
			{
				e.CurrentInstance.ContentChanged -= TabItemContent_ContentChanged;
				e.CurrentInstance.ContentChanged += TabItemContent_ContentChanged;
			}
		}

		private void PaneHolder_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			switch (e.PropertyName)
			{
				case nameof(IShellPanesPage.ActivePaneOrColumn):
					SidebarAdaptiveViewModel.NotifyInstanceRelatedPropertiesChanged(SidebarAdaptiveViewModel.PaneHolder?.ActivePane?.TabBarItemParameter?.NavigationParameter?.ToString());
					UpdateNavToolbarProperties();
					LoadPaneChanged();
					break;
				case nameof(IShellPanesPage.IsMultiPaneActive):
					LoadPaneChanged();
					break;
			}
		}

		private void ContentPageContext_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName is nameof(IContentPageContext.PageType))
				LoadPaneChanged();
		}

		private void UpdateNavToolbarProperties()
		{
			var toolbarViewModel = SidebarAdaptiveViewModel.PaneHolder?.ActivePaneOrColumn?.ToolbarViewModel;

			if (NavToolbar is not null && !ReferenceEquals(NavToolbar.ViewModel, toolbarViewModel))
				NavToolbar.ViewModel = toolbarViewModel;

			if (InnerNavigationToolbar is not null && !ReferenceEquals(InnerNavigationToolbar.ViewModel, toolbarViewModel))
				InnerNavigationToolbar.ViewModel = toolbarViewModel;
		}

		protected override void OnNavigatedTo(NavigationEventArgs e)
		{
			_ = ViewModel.OnNavigatedToAsync(e);
		}

		protected override async void OnPreviewKeyDown(KeyRoutedEventArgs e) => await OnPreviewKeyDownAsync(e);

		[DynamicWindowsRuntimeCast(typeof(DependencyObject))]
		[DynamicWindowsRuntimeCast(typeof(TextBlock))]
		[DynamicWindowsRuntimeCast(typeof(FrameworkElement))]
		private async Task OnPreviewKeyDownAsync(KeyRoutedEventArgs e)
		{
			base.OnPreviewKeyDown(e);

			switch (e.Key)
			{
				case VirtualKey.Menu:
				case VirtualKey.Control:
				case VirtualKey.Shift:
				case VirtualKey.LeftWindows:
				case VirtualKey.RightWindows:
					break;
				default:
					var currentModifiers = HotKeyHelpers.GetCurrentKeyModifiers();
					HotKey hotKey = new((Keys)e.Key, currentModifiers);
					var source = e.OriginalSource as DependencyObject;

					// A textbox takes precedence over certain hotkeys.
					if (source?.FindAscendantOrSelf<TextBox>() is not null)
						break;

					// Execute command for hotkey
					var command = Commands[hotKey];

					// The "@" key depends on the active keyboard layout
					if (command.Code is CommandCodes.None && !Commands.GoToFolderAlias.IsCustomHotKeys && GoToFolderAliasAction.IsAtHotKey(hotKey))
						command = Commands.GoToFolderAlias;
					else if (command.Code is CommandCodes.GoToFolderAlias && !command.IsCustomHotKeys && !GoToFolderAliasAction.IsAtHotKey(hotKey))
						break;

					if (command.Code is CommandCodes.OpenItem && (source?.FindAscendantOrSelf<Omnibar>() is not null || source?.FindAscendantOrSelf<AppBarButton>() is not null))
						break;

					// Prevent ctrl + c from overriding copy in textblocks 					
					if (currentModifiers == KeyModifiers.Ctrl && e.Key is VirtualKey.C && (FrameworkElement)FocusManager.GetFocusedElement(MainWindow.Instance.Content.XamlRoot) is TextBlock)
						break;

					if (command.Code is not CommandCodes.None && keyReleased)
					{
						keyReleased = false;
						e.Handled = command.IsExecutable;

						// Opening several files from within the key event handler crashes, so only that command runs after the handler returns
						if (command.Code is CommandCodes.OpenItem)
							DispatcherQueue.TryEnqueue(async () => await command.ExecuteAsync());
						else
							await command.ExecuteAsync();
					}
					break;
			}
		}

		protected override void OnPreviewKeyUp(KeyRoutedEventArgs e)
		{
			base.OnPreviewKeyUp(e);

			switch (e.Key)
			{
				case VirtualKey.Menu:
				case VirtualKey.Control:
				case VirtualKey.Shift:
				case VirtualKey.LeftWindows:
				case VirtualKey.RightWindows:
					break;
				default:
					keyReleased = true;
					break;
			}
		}

		// A workaround for issue with OnPreviewKeyUp not being called when the hotkey displays a dialog
		protected override void OnLostFocus(RoutedEventArgs e)
		{
			base.OnLostFocus(e);

			keyReleased = true;
		}

		private void Page_Loaded(object sender, RoutedEventArgs e)
		{
			ViewModel.OnPageLoaded();

			MainWindow.Instance.AppWindow.Changed += (_, _) => MainWindow.Instance.RaiseSetTitleBarDragRegion(SetTitleBarDragRegion);

			MainWindow.Instance.RaiseSetTitleBarDragRegion(SetTitleBarDragRegion);

			// Notify user that drag and drop is disabled
			// Prompt is disabled in the dev environment to prevent issues with the automation testing 
			// ToDo put this in a StartupPromptService
			if
			(
				AppLifecycleHelper.AppEnvironment is not AppEnvironment.Dev &&
				WindowContext.IsRunningAsAdmin &&
				UserSettingsService.ApplicationSettingsService.ShowRunningAsAdminPrompt
			)
			{
				DispatcherQueue.TryEnqueue(async () => await AppRunningAsAdminPromptAsync());
			}
		}

		private void PreviewPane_Loaded(object sender, RoutedEventArgs e)
		{
			_updateDateDisplayTimer.Start();
		}

		private void PreviewPane_Unloaded(object sender, RoutedEventArgs e)
		{
			_updateDateDisplayTimer.Stop();
		}

		private void UpdateDateDisplayTimer_Tick(object sender, object e)
		{
			if (!App.AppModel.IsMainWindowClosed)
				InfoPane?.ViewModel.UpdateDateDisplay();
			else
				App.Logger.LogWarning("UpdateDateDisplayTimer_Tick: Timer firing after window closed!");
		}

		private void AppModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName != nameof(AppModel.IsMainWindowClosed))
				return;

			// Ticks dispatched during dispatcher queue shutdown crash in CoreMessaging
			if (App.AppModel.IsMainWindowClosed)
				_updateDateDisplayTimer.Stop();
			else if (InfoPane is not null && InfoPane.IsLoaded)
				_updateDateDisplayTimer.Start();
		}

		private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
		{
			switch (InfoPane?.Position)
			{
				case PreviewPanePositions.Right when ContentColumn.ActualWidth == ContentColumn.MinWidth:
					UserSettingsService.InfoPaneSettingsService.VerticalSizePx += e.NewSize.Width - e.PreviousSize.Width;
					UpdatePositioning();
					break;
				case PreviewPanePositions.Bottom when ContentRow.ActualHeight == ContentRow.MinHeight:
					UserSettingsService.InfoPaneSettingsService.HorizontalSizePx += e.NewSize.Height - e.PreviousSize.Height;
					UpdatePositioning();
					break;
			}
		}

		private void SidebarControl_Loaded(object sender, RoutedEventArgs e)
		{
			// Set the correct tab margin on startup
			SidebarAdaptiveViewModel.UpdateTabControlMargin();
			SidebarAdaptiveViewModel.EnsureTabExpansionTrackingInitialized();

			SidebarControl.HoverToOpenDelay = TimeSpan.FromMilliseconds(Constants.DragAndDrop.HoverToOpenTimespan);
			SidebarControl.HoverToExpandDelay = TimeSpan.FromMilliseconds(Constants.DragAndDrop.HoverToExpandTimespan);

			// VM.SidebarDisplayMode rejects Minimal (it only tracks user preference) so the flat tree mirrors SidebarView.DisplayMode separately.
			SidebarAdaptiveViewModel.ActualDisplayMode = SidebarControl.DisplayMode;
			SidebarControl.RegisterPropertyChangedCallback(SidebarView.DisplayModeProperty, (_, _) =>
			{
				if (SidebarControl.DisplayMode is not SidebarDisplayMode.Minimal)
					NavToolbar.MoveSidebarPaneToggleButtonFocusToActivePane();

				SidebarAdaptiveViewModel.ActualDisplayMode = SidebarControl.DisplayMode;
			});
		}

		private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e) => LoadPaneChanged();

		private void UpdatePositioning()
		{
			var infoPane = InfoPane;
			if (!ReferenceEquals(_lastInfoPaneInstance, infoPane))
			{
				_lastInfoPaneInstance = infoPane;
				_lastInfoPaneVisualState = null;
				_lastVerticalSizePx = double.NaN;
				_lastHorizontalSizePx = double.NaN;
				_lastInfoPaneRootWidth = double.NaN;
				_lastInfoPaneRootHeight = double.NaN;
			}

			if (infoPane is null || !ViewModel.ShouldPreviewPaneBeActive)
			{
				if (_lastInfoPaneVisualState != "InfoPanePositionNone")
				{
					VisualStateManager.GoToState(this, "InfoPanePositionNone", true);
					_lastInfoPaneVisualState = "InfoPanePositionNone";
					_lastVerticalSizePx = double.NaN;
					_lastHorizontalSizePx = double.NaN;
				}
				return;
			}

			var rootWidth = RootGrid.ActualWidth;
			var rootHeight = RootGrid.ActualHeight;
			if (_lastInfoPaneRootWidth != rootWidth || _lastInfoPaneRootHeight != rootHeight)
			{
				infoPane.UpdatePosition(rootWidth, rootHeight);
				_lastInfoPaneRootWidth = rootWidth;
				_lastInfoPaneRootHeight = rootHeight;
			}

			switch (infoPane.Position)
			{
				case PreviewPanePositions.None:
					if (_lastInfoPaneVisualState != "InfoPanePositionNone")
					{
						VisualStateManager.GoToState(this, "InfoPanePositionNone", true);
						_lastInfoPaneVisualState = "InfoPanePositionNone";
					}
					break;
				case PreviewPanePositions.Right:
					var verticalSizePx = UserSettingsService.InfoPaneSettingsService.VerticalSizePx;
					var rightStateChanged = _lastInfoPaneVisualState != "InfoPanePositionRight";
					if (rightStateChanged)
						InfoPaneSizer.ChangeCursor(InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
					if (rightStateChanged || _lastVerticalSizePx != verticalSizePx)
					{
						InfoPaneColumnDefinition.Width = new(verticalSizePx);
						_lastVerticalSizePx = verticalSizePx;
					}
					if (rightStateChanged)
					{
						VisualStateManager.GoToState(this, "InfoPanePositionRight", true);
						_lastInfoPaneVisualState = "InfoPanePositionRight";
						_lastHorizontalSizePx = double.NaN;
					}
					break;
				case PreviewPanePositions.Bottom:
					var horizontalSizePx = UserSettingsService.InfoPaneSettingsService.HorizontalSizePx;
					var bottomStateChanged = _lastInfoPaneVisualState != "InfoPanePositionBottom";
					if (bottomStateChanged)
						InfoPaneSizer.ChangeCursor(InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth));
					if (bottomStateChanged || _lastHorizontalSizePx != horizontalSizePx)
					{
						InfoPaneRowDefinition.Height = new(horizontalSizePx);
						_lastHorizontalSizePx = horizontalSizePx;
					}
					if (bottomStateChanged)
					{
						VisualStateManager.GoToState(this, "InfoPanePositionBottom", true);
						_lastInfoPaneVisualState = "InfoPanePositionBottom";
						_lastVerticalSizePx = double.NaN;
					}
					break;
			}
		}

		private void PaneSplitter_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
		{
			switch (InfoPane?.Position)
			{
				case PreviewPanePositions.Right:
					var width = InfoPane.ActualWidth;
					UserSettingsService.InfoPaneSettingsService.VerticalSizePx = width;
					_lastVerticalSizePx = width;
					break;
				case PreviewPanePositions.Bottom:
					var height = InfoPane.ActualHeight;
					UserSettingsService.InfoPaneSettingsService.HorizontalSizePx = height;
					_lastHorizontalSizePx = height;
					break;
			}

			this.ChangeCursor(InputSystemCursor.Create(InputSystemCursorShape.Arrow));
		}

		private void ApplySidebarWidthState()
		{
			if (UserSettingsService.AppearanceSettingsService.SidebarWidth > 360)
				VisualStateManager.GoToState(this, "LargeSidebarWidthState", true);
			else if (UserSettingsService.AppearanceSettingsService.SidebarWidth > 280)
				VisualStateManager.GoToState(this, "MediumSidebarWidthState", true);
			else
				VisualStateManager.GoToState(this, "SmallSidebarWidthState", true);
		}

		private void LoadPaneChanged()
		{
			try
			{
				var paneHolder = SidebarAdaptiveViewModel.PaneHolder;
				var instanceViewModel = paneHolder?.ActivePane?.InstanceViewModel;
				var isHomePage = !(instanceViewModel?.IsPageTypeNotHome ?? false);
				var isReleaseNotesPage = instanceViewModel?.IsPageTypeReleaseNotes ?? false;
				var isSettingsPage = instanceViewModel?.IsPageTypeSettings ?? false;
				var isMultiPane = paneHolder?.IsMultiPaneActive ?? false;
				var isBigEnough = false;
				if (!App.AppModel.IsMainWindowClosed)
				{
					var bounds = MainWindow.Instance.Bounds;
					isBigEnough = (bounds.Width > 450 && bounds.Height > 450) || (RootGrid.ActualWidth > 700 && bounds.Height > 360);
				}

				ViewModel.ShouldPreviewPaneBeDisplayed = ((!isHomePage && !isReleaseNotesPage && !isSettingsPage) || isMultiPane) && isBigEnough;
				ViewModel.ShouldPreviewPaneBeActive = UserSettingsService.InfoPaneSettingsService.IsInfoPaneEnabled && ViewModel.ShouldPreviewPaneBeDisplayed;

				UpdatePositioning();
			}
			catch (Exception ex)
			{
				// Handle exception in case WinUI Windows is closed
				// (see https://github.com/files-community/Files/issues/15599)

				App.Logger.LogWarning(ex, ex.Message);
			}
		}

		private async void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName == nameof(ViewModel.ShouldPreviewPaneBeActive))
			{
				var infoPaneViewModel = Ioc.Default.GetRequiredService<InfoPaneViewModel>();
				if (ViewModel.ShouldPreviewPaneBeActive)
					await infoPaneViewModel.UpdateSelectedItemPreviewAsync();
				else
					infoPaneViewModel.UnloadPreview();
			}
			else if (e.PropertyName == nameof(ViewModel.SelectedTabItem))
			{
				var selectedTab = ViewModel.SelectedTabItem;
				ShowTabContent(selectedTab);
				DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
				{
					if (ReferenceEquals(ViewModel.SelectedTabItem, selectedTab))
						NavigationHelpers.UpdateWindowTitle(selectedTab);
				});
				HandleSidebarTabChange();
			}
		}

		private void HandleSidebarTabChange()
		{
			var currentOffset = SidebarControl.VerticalScrollOffset;
			if (_previousSidebarTab is not null)
				_sidebarScrollByTab[_previousSidebarTab] = currentOffset;

			var newTab = ViewModel.SelectedTabItem;
			_previousSidebarTab = newTab;

			if (newTab is null)
				return;

			var savedOffset = _sidebarScrollByTab.GetValueOrDefault(newTab);
			if (Math.Abs(currentOffset - savedOffset) < 0.5)
				return;

			// Defer to after the flat-tree's tab-state restoration dispatcher work so the content extent has caught up before scrolling.
			DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
			{
				if (ReferenceEquals(ViewModel.SelectedTabItem, newTab) &&
					Math.Abs(SidebarControl.VerticalScrollOffset - savedOffset) >= 0.5)
					SidebarControl.ScrollToVerticalOffset(savedOffset);
			});
		}

		private void ShowTabContent(TabBarItem? tab)
		{
			if (ReferenceEquals(_visibleTab, tab))
				return;

			if (_visibleTab?.ContentFrame is { } previous)
				previous.Visibility = Visibility.Collapsed;

			_visibleTab = tab;
			if (tab?.ContentFrame is not { } frame)
				return;

			frame.Visibility = Visibility.Visible;
			if (!_mountedTabs.Remove(tab))
				PageContent.Children.Add(frame);
			_mountedTabs.AddFirst(tab);

			// Only the active frame is visible. Retain a few recent views without laying out every open tab.
			if (_mountedTabs.Count > MountedTabLimit && _mountedTabs.Last is { } oldest)
				UnmountTab(oldest.Value);
		}

		private void UnmountTab(TabBarItem tab)
		{
			if (_mountedTabs.Remove(tab) && tab.ContentFrame is { } frame)
				PageContent.Children.Remove(frame);

			if (ReferenceEquals(_visibleTab, tab))
				_visibleTab = null;
		}

		private void AppInstances_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
		{
			if (e.Action == NotifyCollectionChangedAction.Move)
				return;

			if (e.Action == NotifyCollectionChangedAction.Reset)
			{
				PageContent.Children.Clear();
				_mountedTabs.Clear();
				_visibleTab = null;
				_sidebarScrollByTab.Clear();
				_previousSidebarTab = null;
				return;
			}

			if (e.OldItems is not null)
			{
				foreach (TabBarItem tab in e.OldItems)
					DetachTabContent(tab);
			}
		}

		internal void DetachTabContent(TabBarItem tabItem)
		{
			UnmountTab(tabItem);
			_sidebarScrollByTab.Remove(tabItem);
			if (ReferenceEquals(_previousSidebarTab, tabItem))
				_previousSidebarTab = null;
		}

		private void RootGrid_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
		{
			switch (e.Key)
			{
				case VirtualKey.Menu:
				case VirtualKey.Control:
				case VirtualKey.Shift:
				case VirtualKey.LeftWindows:
				case VirtualKey.RightWindows:
					break;
				default:
					var currentModifiers = HotKeyHelpers.GetCurrentKeyModifiers();
					HotKey hotKey = new((Keys)e.Key, currentModifiers);

					// Prevents the arrow key events from navigating the list instead of switching compact overlay
					if (Commands[hotKey].Code is CommandCodes.EnterCompactOverlay or CommandCodes.ExitCompactOverlay)
						Focus(FocusState.Keyboard);
					break;
			}
		}

		private void NavToolbar_Loaded(object sender, RoutedEventArgs e) => UpdateNavToolbarProperties();

		private void PaneSplitter_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
		{
			this.ChangeCursor(InputSystemCursor.Create(InfoPane.Position == PreviewPanePositions.Right ?
				InputSystemCursorShape.SizeWestEast : InputSystemCursorShape.SizeNorthSouth));
		}

		private void SettingsButton_AccessKeyInvoked(UIElement sender, AccessKeyInvokedEventArgs args)
		{
			// Suppress access key invocation if any dialog is open
			if (VisualTreeHelper.GetOpenPopupsForXamlRoot(MainWindow.Instance.Content.XamlRoot).Any())
				args.Handled = true;
		}

		private void Page_PointerReleased(object sender, PointerRoutedEventArgs e)
		{
			// Workaround for issue where clicking an empty area in the window (toolbar, title bar etc) prevents keyboard
			// shortcuts from working properly, see https://github.com/microsoft/microsoft-ui-xaml/issues/6467
			DispatcherQueue.TryEnqueue(() => ContentPageContext.ShellPage?.PaneHolder?.FocusActivePane());
		}

		private void SidebarControl_ItemContextInvoked(object sender, ItemContextInvokedArgs e)
		{
			SidebarAdaptiveViewModel.HandleItemContextInvokedAsync(sender, e);
		}

		private void SidebarControl_ItemDragOver(object sender, ItemDragOverEventArgs e)
		{
			e.DeferUntil(SafetyExtensions.IgnoreExceptions(async () =>
			{
				await SidebarAdaptiveViewModel.HandleItemDragOverAsync(e);
			}, App.Logger));
		}

		private async void SidebarControl_ItemDropped(object sender, ItemDroppedEventArgs e)
		{
			// GetDeferral()/Complete() can throw COMException if the underlying drag operation has already been released (e.g. canceled by the system or window closed)
			var deferral = SafetyExtensions.IgnoreExceptions(() => e.RawEvent.GetDeferral(), App.Logger);

			await SafetyExtensions.IgnoreExceptions(async () =>
			{
				await SidebarAdaptiveViewModel.HandleItemDroppedAsync(e);
			}, App.Logger);

			if (deferral is not null)
				SafetyExtensions.IgnoreExceptions(() => deferral.Complete(), App.Logger);
		}

		private void SidebarControl_ItemInvoked(object sender, ItemInvokedEventArgs e)
		{
			if (sender is not SidebarItem { Item: ISidebarItemModel item })
				return;

			if (item is INavigationControlItem navItem &&
				string.Equals(navItem.Path, "Settings", StringComparison.OrdinalIgnoreCase))
				_ = AnimateSettingsIconAsync();

			SidebarAdaptiveViewModel.HandleItemInvokedAsync(item, e.PointerUpdateKind);
		}

		private async Task AnimateSettingsIconAsync()
		{
			AnimatedIcon.SetState(SettingAnimatedIcon, "Pressed");
			await Task.Delay(140);
			AnimatedIcon.SetState(SettingAnimatedIcon, "Normal");
		}
	}
}
