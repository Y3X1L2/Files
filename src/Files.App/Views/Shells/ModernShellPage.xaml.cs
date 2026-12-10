// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using System.IO;
using Windows.System;
using WinRT;

namespace Files.App.Views.Shells
{
	public sealed partial class ModernShellPage : BaseShellPage
	{
		protected override Frame ItemDisplay
			=> ItemDisplayFrame;

		private NavigationInteractionTracker _navigationInteractionTracker;
		private NavigationArguments? _frameNavigationArguments;

		private NavigationParams? _NavParams;
		public NavigationParams? NavParams
		{
			get => _NavParams;
			set
			{
				if (value != _NavParams)
				{
					_NavParams = value;

					if (IsLoaded)
						OnNavigationParamsChanged();
				}
			}
		}

		public ModernShellPage() : base(new CurrentInstanceViewModel())
		{
			InitializeComponent();

			ShellViewModel = new ShellViewModel(InstanceViewModel.FolderSettings);
			ShellViewModel.WorkingDirectoryModified += ViewModel_WorkingDirectoryModified;
			ShellViewModel.ItemLoadStatusChanged += FilesystemViewModel_ItemLoadStatusChanged;
			ShellViewModel.DirectoryInfoUpdated += FilesystemViewModel_DirectoryInfoUpdated;
			ShellViewModel.PageTypeUpdated += FilesystemViewModel_PageTypeUpdated;
			ShellViewModel.OnSelectionRequestedEvent += FilesystemViewModel_OnSelectionRequestedEvent;
			ShellViewModel.GitDirectoryUpdated += FilesystemViewModel_GitDirectoryUpdated;
			ShellViewModel.FocusFilterHeader += ShellViewModel_FocusFilterHeader;

			ToolbarViewModel.PathControlDisplayText = Strings.Home.GetLocalizedResource();
			ToolbarViewModel.RefreshWidgetsRequested += ModernShellPage_RefreshWidgetsRequested;

			ContentChanged += ModernShellPage_ContentChanged;

			_navigationInteractionTracker = new NavigationInteractionTracker(this, BackIcon, ForwardIcon);
			_navigationInteractionTracker.NavigationRequested += OverscrollNavigationRequested;
		}

		private async void ShellViewModel_FocusFilterHeader(object? sender, EventArgs e)
		{
			// Delay to ensure the UI is ready for focus
			await Task.Delay(100);
			if (FilterTextBox?.IsLoaded ?? false)
				FilterTextBox.Focus(FocusState.Programmatic);
		}

		private void ModernShellPage_RefreshWidgetsRequested(object? sender, EventArgs e)
		{
			if (ItemDisplayFrame?.Content is HomePage currentPage)
				currentPage.ViewModel.RefreshWidgetList();
		}

		private void ModernShellPage_ContentChanged(object? sender, TabBarItemParameter e)
		{
			UpdateStatusBarProperties();
			NotifyPropertyChanged(nameof(IsStatusBarVisible));
		}

		private void UpdateStatusBarProperties()
		{
			var contentPage = SlimContentPage is ColumnsLayoutPage columnsLayoutPage
				? columnsLayoutPage.ActiveColumnShellPage?.SlimContentPage
				: SlimContentPage;

			StatusBar.StatusBarViewModel = contentPage?.StatusBarViewModel;
			StatusBar.SelectedItemsPropertiesViewModel = contentPage?.SelectedItemsPropertiesViewModel;

			// The view model's own triggers can all fire before this page's content is
			// assigned (e.g. restoring a session inside an archive), so re-evaluate the
			// ZIP encoding selector once the content page is wired up
			_ = contentPage?.StatusBarViewModel.UpdateZipEncodingStateAsync();
		}

		protected override void OnNavigatedTo(NavigationEventArgs eventArgs)
		{
			base.OnNavigatedTo(eventArgs);

			if (eventArgs.Parameter is string navPath)
				NavParams = new NavigationParams { NavPath = navPath };
			else if (eventArgs.Parameter is NavigationParams navParams)
				NavParams = navParams;
		}

		protected override void ShellPage_NavigationRequested(object sender, PathNavigationEventArgs e)
		{
			var pageType = InstanceViewModel.FolderSettings.GetLayoutType(e.ItemPath);
			NavigateDirectory(pageType, new NavigationArguments()
			{
				NavPathParam = e.ItemPath,
				AssociatedTabInstance = this
			}, isParentNavigation: IsParentOf(e.ItemPath, _frameNavigationArguments?.NavPathParam));
		}

		protected override void OnNavigationParamsChanged()
		{
			var navParams = NavParams;
			if (string.IsNullOrEmpty(navParams?.NavPath) || navParams.NavPath == "Home")
			{
				NavigateHome();
			}
			else if (navParams.NavPath == "ReleaseNotes")
			{
				NavigateToReleaseNotes();
			}
			else if (navParams.NavPath == "Settings")
			{
				NavigateToSettings(navParams.SelectItem);
			}
			else
			{
				var isTagSearch = navParams.NavPath.StartsWith("tag:");

				ItemDisplayFrame.Navigate(
					InstanceViewModel.FolderSettings.GetLayoutType(navParams.NavPath),
					new NavigationArguments()
					{
						NavPathParam = navParams.NavPath,
						SelectItems = !string.IsNullOrWhiteSpace(navParams.SelectItem) ? (string[])[navParams.SelectItem] : null,
						IsSearchResultPage = isTagSearch,
						SearchPathParam = isTagSearch ? "Home" : null,
						SearchQuery = isTagSearch ? navParams.NavPath : null,
						AssociatedTabInstance = this
					});
			}
		}

		protected override async void ViewModel_WorkingDirectoryModified(object? sender, WorkingDirectoryModifiedEventArgs e)
		{
			if (e is null || string.IsNullOrWhiteSpace(e.Path))
				return;

			if (e.IsLibrary)
				await UpdatePathUIToWorkingDirectoryAsync(null, e.Name);
			else
				await UpdatePathUIToWorkingDirectoryAsync(e.Path);
		}

		private async void ItemDisplayFrame_Navigated(object sender, NavigationEventArgs e)
		{
			var parameters = (NavigationArguments)e.Parameter;
			_frameNavigationArguments = parameters;
			ContentPage = await GetContentOrNullAsync();
			if (ReferenceEquals(_frameNavigationArguments, parameters))
				UpdateNavigationState(parameters);
		}

		private void UpdateNavigationState(NavigationArguments parameters)
		{
			ToolbarViewModel.UpdateAdditionalActions();
			if (ItemDisplayFrame.CurrentSourcePageType == typeof(DetailsLayoutPage) ||
				ItemDisplayFrame.CurrentSourcePageType == typeof(GridLayoutPage))
			{
				// Reset DataGrid Rows that may be in "cut" command mode
				ContentPage?.ResetItemOpacity();
			}

			var isTagSearch = parameters.NavPathParam is not null && parameters.NavPathParam.StartsWith("tag:");
			TabBarItemParameter = new()
			{
				InitialPageType = typeof(ModernShellPage),
				NavigationParameter = parameters.IsSearchResultPage && !isTagSearch ? parameters.SearchPathParam : parameters.NavPathParam
			};

			if (parameters.IsLayoutSwitch)
				FilesystemViewModel_DirectoryInfoUpdated(this, EventArgs.Empty);

			// Update the ShellViewModel with the current working directory
			// Fixes https://github.com/files-community/Files/issues/17469
			if (parameters.IsSearchResultPage == false)
				ShellViewModel!.IsSearchResults = false;

			_navigationInteractionTracker.CanNavigateBackward = CanNavigateBackward;
			_navigationInteractionTracker.CanNavigateForward = CanNavigateForward;
		}

		private void OverscrollNavigationRequested(object? sender, OverscrollNavigationEventArgs e)
		{
			switch (e)
			{
				case OverscrollNavigationEventArgs.Forward:
					Forward_Click();
					break;

				case OverscrollNavigationEventArgs.Back:
					Back_Click();
					break;
			}
		}

		public override void Back_Click()
		{
			ToolbarViewModel.CanGoBack = false;
			if (!ItemDisplayFrame.CanGoBack)
				return;

			NavigateHistory(isBack: true);
		}

		public override void Forward_Click()
		{
			ToolbarViewModel.CanGoForward = false;
			if (!ItemDisplayFrame.CanGoForward)
				return;

			NavigateHistory(isBack: false);
		}

		private void NavigateHistory(bool isBack)
		{
			var sourceStack = isBack ? ItemDisplayFrame.BackStack : ItemDisplayFrame.ForwardStack;
			if (sourceStack.Count == 0)
				return;

			var entry = sourceStack[^1];
			var resolvedLayoutType = HandleBackForwardRequest(entry);

			if (resolvedLayoutType == entry.SourcePageType &&
				TryGetInPlaceLayoutPage(entry.SourcePageType, out var layoutPage) &&
				_frameNavigationArguments is { IsSearchResultPage: false, NavPathParam: { } previousPath } current &&
				entry.Parameter is NavigationArguments { IsSearchResultPage: false, NavPathParam: { } targetPath } targetArgs &&
				ReferenceEquals(targetArgs.AssociatedTabInstance, this) &&
				IsInPlaceEligiblePath(previousPath) &&
				IsInPlaceEligiblePath(targetPath))
			{
				var targetStack = isBack ? ItemDisplayFrame.ForwardStack : ItemDisplayFrame.BackStack;
				sourceStack.RemoveAt(sourceStack.Count - 1);
				targetStack.Add(new PageStackEntry(entry.SourcePageType, current.Copy(), new SuppressNavigationTransitionInfo()));

				var navigationArgs = ReferenceEquals(targetArgs, current) ? targetArgs.Copy() : targetArgs;
				navigationArgs.IsLayoutSwitch = false;
				current.NavPathParam = targetPath;
				current.SelectItems = navigationArgs.SelectItems;
				current.IsLayoutSwitch = false;

				_ = layoutPage.NavigateToDirectoryInPlaceAsync(navigationArgs, isParentNavigation: IsParentOf(targetPath, previousPath));
				UpdateNavigationState(navigationArgs);
				ToolbarViewModel.CanGoBack = ItemDisplayFrame.CanGoBack;
				ToolbarViewModel.CanGoForward = ItemDisplayFrame.CanGoForward;
				return;
			}

			if (isBack)
			{
				if (ItemDisplayFrame.CanGoBack)
					ItemDisplayFrame.GoBack();
			}
			else
			{
				if (ItemDisplayFrame.CanGoForward)
					ItemDisplayFrame.GoForward();
			}
		}

		public override void Up_Click()
		{
			if (!ToolbarViewModel.CanNavigateToParent)
				return;

			ToolbarViewModel.CanNavigateToParent = false;
			if (string.IsNullOrEmpty(ShellViewModel?.WorkingDirectory))
				return;

			bool isPathRooted = string.Equals(ShellViewModel.WorkingDirectory, PathNormalization.GetPathRoot(ShellViewModel.WorkingDirectory), StringComparison.OrdinalIgnoreCase);
			if (isPathRooted)
			{
				ItemDisplayFrame.Navigate(
					typeof(HomePage),
					new NavigationArguments()
					{
						NavPathParam = "Home",
						AssociatedTabInstance = this
					},
					new SuppressNavigationTransitionInfo());
			}
			else
			{
				string parentDirectoryOfPath = ShellViewModel.WorkingDirectory.TrimEnd('\\', '/');

				var lastSlashIndex = parentDirectoryOfPath.LastIndexOf('\\');
				if (lastSlashIndex == -1)
					lastSlashIndex = parentDirectoryOfPath.LastIndexOf('/');
				if (lastSlashIndex != -1)
					parentDirectoryOfPath = ShellViewModel.WorkingDirectory.Remove(lastSlashIndex);
				if (parentDirectoryOfPath.EndsWith(':'))
					parentDirectoryOfPath += '\\';

				SelectSidebarItemFromPath();
				var pageType = InstanceViewModel.FolderSettings.GetLayoutType(parentDirectoryOfPath);
				NavigateDirectory(pageType, new NavigationArguments
				{
					NavPathParam = parentDirectoryOfPath,
					AssociatedTabInstance = this,
				}, isParentNavigation: true);
			}
		}

		public override void Dispose()
		{
			Bindings.StopTracking();
			ContentChanged -= ModernShellPage_ContentChanged;
			ToolbarViewModel.RefreshWidgetsRequested -= ModernShellPage_RefreshWidgetsRequested;
			if (ShellViewModel is not null)
				ShellViewModel.FocusFilterHeader -= ShellViewModel_FocusFilterHeader;
			ItemDisplayFrame.Navigated -= ItemDisplayFrame_Navigated;
			_navigationInteractionTracker.NavigationRequested -= OverscrollNavigationRequested;
			_navigationInteractionTracker.Dispose();

			base.Dispose();
		}

		public override void NavigateHome()
		{
			ItemDisplayFrame.Navigate(
				typeof(HomePage),
				new NavigationArguments()
				{
					NavPathParam = "Home",
					AssociatedTabInstance = this
				},
				new SuppressNavigationTransitionInfo());
		}

		public override void NavigateToReleaseNotes()
		{
			ItemDisplayFrame.Navigate(
				typeof(ReleaseNotesPage),
				new NavigationArguments()
				{
					NavPathParam = "ReleaseNotes",
					AssociatedTabInstance = this
				},
				new SuppressNavigationTransitionInfo());
		}

		public override void NavigateToSettings(string? selectItem = null)
		{
			ItemDisplayFrame.Navigate(
				typeof(SettingsPage),
				new NavigationArguments()
				{
					NavPathParam = "Settings",
					SelectItems = !string.IsNullOrWhiteSpace(selectItem) ? new[] { selectItem } : null,
					AssociatedTabInstance = this
				},
				new SuppressNavigationTransitionInfo());
		}

		[DynamicWindowsRuntimeCast(typeof(BaseLayoutPage))]
		public override void NavigateToPath(string? navigationPath, Type? sourcePageType, NavigationArguments? navArgs = null)
		{
			var shellViewModel = ShellViewModel!;
			shellViewModel.FilesAndFoldersFilter = null;

			if (sourcePageType is null && !string.IsNullOrEmpty(navigationPath))
				sourcePageType = InstanceViewModel.FolderSettings.GetLayoutType(navigationPath);

			if (navArgs is not null && navArgs.AssociatedTabInstance is not null)
			{
				NavigateDirectory(sourcePageType, navArgs);
			}
			else
			{
				if (string.IsNullOrEmpty(navigationPath))
					return;

				// The requested path can be newer than WorkingDirectory while navigation is pending.
				if (ItemDisplayFrame.CurrentSourcePageType == sourcePageType &&
					ItemDisplayFrame.Content is BaseLayoutPage { CurrentNavigationArguments: { IsSearchResultPage: false, NavPathParam: { } currentPath } } &&
					navigationPath.TrimEnd(Path.DirectorySeparatorChar).Equals(currentPath.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
				{
					if (InstanceViewModel?.FolderSettings is LayoutPreferencesManager fsModel)
						fsModel.IsLayoutModeChanging = false;

					return;
				}

				NavigateDirectory(sourcePageType, new NavigationArguments
				{
					NavPathParam = navigationPath,
					AssociatedTabInstance = this,
				});
			}

			ToolbarViewModel.PathControlDisplayText = shellViewModel.WorkingDirectory;
		}

		private void NavigateDirectory(Type? pageType, NavigationArguments args, bool isParentNavigation = false)
		{
			if (TryGetInPlaceLayoutPage(pageType, out var layoutPage) &&
				_frameNavigationArguments is { IsSearchResultPage: false, NavPathParam: { } previousPath } current &&
				args is { IsSearchResultPage: false, IsLayoutSwitch: false, NavPathParam: { } path } &&
				ReferenceEquals(args.AssociatedTabInstance, this) &&
				IsInPlaceEligiblePath(previousPath) &&
				IsInPlaceEligiblePath(path))
			{
				// The Frame keeps the current parameter for its back/forward journal. Record the
				// previous location before retargeting that parameter while keeping the page mounted.
				ItemDisplayFrame.BackStack.Add(new PageStackEntry(ItemDisplayFrame.CurrentSourcePageType, current.Copy(), new SuppressNavigationTransitionInfo()));
				ItemDisplayFrame.ForwardStack.Clear();
				current.NavPathParam = path;
				current.SelectItems = args.SelectItems;
				current.IsLayoutSwitch = false;
				_ = layoutPage.NavigateToDirectoryInPlaceAsync(args, isParentNavigation);
				UpdateNavigationState(args);
				ToolbarViewModel.CanGoBack = ItemDisplayFrame.CanGoBack;
				ToolbarViewModel.CanGoForward = ItemDisplayFrame.CanGoForward;
				return;
			}

			ItemDisplayFrame.Navigate(pageType, args, new SuppressNavigationTransitionInfo());
		}

		[DynamicWindowsRuntimeCast(typeof(BaseLayoutPage))]
		private bool TryGetInPlaceLayoutPage(Type? pageType, out BaseLayoutPage layoutPage)
		{
			if ((pageType == typeof(DetailsLayoutPage) || pageType == typeof(GridLayoutPage)) &&
				pageType == ItemDisplayFrame.CurrentSourcePageType &&
				ItemDisplayFrame.Content is BaseLayoutPage { IsLoaded: true } page &&
				(page is DetailsLayoutPage || page is GridLayoutPage) &&
				ReferenceEquals(ContentPage, page) &&
				ItemDisplayFrame.IsNavigationStackEnabled)
			{
				layoutPage = page;
				return true;
			}

			layoutPage = null!;
			return false;
		}

		private static bool IsInPlaceEligiblePath(string? path)
		{
			return path is { Length: > 2 } &&
				path[1] == ':' &&
				Path.IsPathFullyQualified(path) &&
				!ZipStorageFolder.IsZipPath(path) &&
				!LibraryManager.IsLibraryPath(path);
		}

		private static bool IsParentOf(string? candidateAncestor, string? path)
		{
			var ancestor = candidateAncestor.TrimPath();
			var descendant = path.TrimPath();
			if (string.IsNullOrEmpty(ancestor) || string.IsNullOrEmpty(descendant) ||
				descendant.Length <= ancestor.Length ||
				!descendant.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			return descendant[ancestor.Length] == Path.DirectorySeparatorChar ||
				descendant[ancestor.Length] == Path.AltDirectorySeparatorChar;
		}

		private void FilterTextBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
		{
			if (e.Key is VirtualKey.Escape &&
				SlimContentPage is BaseGroupableLayoutPage { IsLoaded: true } svb)
				SlimContentPage.ItemManipulationModel.FocusFileList();
		}
	}
}
