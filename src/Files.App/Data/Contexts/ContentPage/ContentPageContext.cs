// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Files.App.Data.Contexts
{
	internal sealed partial class ContentPageContext : ObservableObject, IContentPageContext
	{
		private static readonly IReadOnlyList<ListedItem> emptyItems = Enumerable.Empty<ListedItem>().ToImmutableList();

		private readonly IMultiPanesContext context = Ioc.Default.GetRequiredService<IMultiPanesContext>();

		private ShellViewModel? filesystemViewModel;

		private Type pageLayoutType = typeof(DetailsLayoutPage);
		private ListedItem? folder;
		private bool hasItem;
		private bool canRefresh;
		private bool canGoBack;
		private bool canGoForward;
		private bool canNavigateToParent;
		private bool canCreateItem;
		private bool isMultiPaneAvailable;
		private bool isMultiPaneActive;
		private bool isGitRepository;
		private bool canExecuteGitAction;
		private string? solutionFilePath;

		public IShellPage? ShellPage => context?.ActivePaneOrColumn;

		public Type PageLayoutType => ShellPage?.CurrentPageType ?? typeof(DetailsLayoutPage);

		private ContentPageTypes pageType = ContentPageTypes.None;
		public ContentPageTypes PageType => pageType;

		public ListedItem? Folder => ShellPage?.ShellViewModel?.CurrentFolder;

		public bool HasItem => ShellPage?.ToolbarViewModel?.HasItem ?? false;

		public bool HasSelection => SelectedItems.Count is not 0;
		public ListedItem? SelectedItem => SelectedItems.Count is 1 ? SelectedItems[0] : null;

		private IReadOnlyList<ListedItem> selectedItems = emptyItems;
		public IReadOnlyList<ListedItem> SelectedItems => selectedItems;

		public bool CanRefresh => ShellPage is not null && ShellPage.ToolbarViewModel.CanRefresh;

		public bool CanGoBack => ShellPage is not null && ShellPage.ToolbarViewModel.CanGoBack;

		public bool CanGoForward => ShellPage is not null && ShellPage.ToolbarViewModel.CanGoForward;

		public bool CanNavigateToParent => ShellPage is not null && ShellPage.ToolbarViewModel.CanNavigateToParent;

		public bool CanCreateItem => GetCanCreateItem();

		public bool IsMultiPaneAvailable => ShellPage is not null && ShellPage.PaneHolder is not null && ShellPage.PaneHolder.IsMultiPaneAvailable;

		public bool IsMultiPaneActive => ShellPage is not null && ShellPage.PaneHolder is not null && ShellPage.PaneHolder.IsMultiPaneActive;

		public bool IsGitRepository => ShellPage is not null && ShellPage.InstanceViewModel.IsGitRepository;

		public bool CanExecuteGitAction => IsGitRepository && !GitHelpers.IsExecutingGitAction;

		public string? SolutionFilePath => ShellPage?.ShellViewModel?.SolutionFilePath;

		public ContentPageContext()
		{
			context.ActivePaneChanging += Context_Changing;
			context.ActivePaneChanged += Context_Changed;
			GitHelpers.IsExecutingGitActionChanged += GitHelpers_IsExecutingGitActionChanged;

			Update();
			folder = Folder;
		}

		// XAML bindings can be torn down during navigation/tab switches; swallow the resulting COMException
		// rather than propagating it through CsWinRT's native delegate boundaries.
		protected override void OnPropertyChanged(PropertyChangedEventArgs e)
		{
			try
			{
				base.OnPropertyChanged(e);
			}
			catch (COMException ex)
			{
				// Expected during app/pane/tab teardown when XAML bindings are destroyed
				App.Logger.LogInformation($"ContentPageContext.OnPropertyChanged: Suppressed COMException for property '{e.PropertyName}': {ex.HResult}");
			}
		}

		private void GitHelpers_IsExecutingGitActionChanged(object? sender, PropertyChangedEventArgs e)
		{
			NotifyIfChanged(ref canExecuteGitAction, CanExecuteGitAction, nameof(CanExecuteGitAction));
		}

		private void Context_Changing(object? sender, EventArgs e)
		{
			if (ShellPage is IShellPage page)
			{
				page.PropertyChanged -= Page_PropertyChanged;
				page.ContentChanged -= Page_ContentChanged;
				page.InstanceViewModel.PropertyChanged -= InstanceViewModel_PropertyChanged;
				page.ToolbarViewModel.PropertyChanged -= ToolbarViewModel_PropertyChanged;

				if (page.PaneHolder is not null)
					page.PaneHolder.PropertyChanged -= PaneHolder_PropertyChanged;
			}

			if (filesystemViewModel is not null)
				filesystemViewModel.PropertyChanged -= FilesystemViewModel_PropertyChanged;
			filesystemViewModel = null;

			OnPropertyChanging(nameof(ShellPage));
		}
		private void Context_Changed(object? sender, EventArgs e)
		{
			if (ShellPage is IShellPage page)
			{
				page.PropertyChanged += Page_PropertyChanged;
				page.ContentChanged += Page_ContentChanged;
				page.InstanceViewModel.PropertyChanged += InstanceViewModel_PropertyChanged;
				page.ToolbarViewModel.PropertyChanged += ToolbarViewModel_PropertyChanged;

				if (page.PaneHolder is not null)
					page.PaneHolder.PropertyChanged += PaneHolder_PropertyChanged;
			}

			filesystemViewModel = ShellPage?.ShellViewModel;
			if (filesystemViewModel is not null)
				filesystemViewModel.PropertyChanged += FilesystemViewModel_PropertyChanged;

			Update();
			OnPropertyChanged(nameof(ShellPage));
			NotifyIfChanged(ref folder, Folder, nameof(Folder));
		}

		private void Page_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			switch (e.PropertyName)
			{
				case nameof(ShellPage.CurrentPageType):
					NotifyIfChanged(ref pageLayoutType, PageLayoutType, nameof(PageLayoutType));
					break;
				case nameof(ShellPage.PaneHolder):
					NotifyIfChanged(ref isMultiPaneAvailable, IsMultiPaneAvailable, nameof(IsMultiPaneAvailable));
					NotifyIfChanged(ref isMultiPaneActive, IsMultiPaneActive, nameof(IsMultiPaneActive));
					break;
				case nameof(ShellPage.ShellViewModel):
					if (filesystemViewModel is not null)
						filesystemViewModel.PropertyChanged -= FilesystemViewModel_PropertyChanged;
					filesystemViewModel = ShellPage?.ShellViewModel;
					if (filesystemViewModel is not null)
						filesystemViewModel.PropertyChanged += FilesystemViewModel_PropertyChanged;
					OnPropertyChanged(nameof(Folder));
					break;
			}
		}

		private void Page_ContentChanged(object? sender, TabBarItemParameter e)
		{
			Update();
			NotifyIfChanged(ref folder, Folder, nameof(Folder));
		}

		private void PaneHolder_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			switch (e.PropertyName)
			{
				case nameof(IShellPanesPage.IsMultiPaneAvailable):
					NotifyIfChanged(ref isMultiPaneAvailable, IsMultiPaneAvailable, nameof(IsMultiPaneAvailable));
					break;
				case nameof(IShellPanesPage.IsMultiPaneActive):
					NotifyIfChanged(ref isMultiPaneActive, IsMultiPaneActive, nameof(IsMultiPaneActive));
					break;
			}
		}

		private void InstanceViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			switch (e.PropertyName)
			{
				case nameof(CurrentInstanceViewModel.IsPageTypeNotHome):
				case nameof(CurrentInstanceViewModel.IsPageTypeRecycleBin):
				case nameof(CurrentInstanceViewModel.IsPageTypeZipFolder):
				case nameof(CurrentInstanceViewModel.IsPageTypeFtp):
				case nameof(CurrentInstanceViewModel.IsPageTypeLibrary):
				case nameof(CurrentInstanceViewModel.IsPageTypeCloudDrive):
				case nameof(CurrentInstanceViewModel.IsPageTypeMtpDevice):
				case nameof(CurrentInstanceViewModel.IsPageTypeSearchResults):
				case nameof(CurrentInstanceViewModel.IsPageTypeReleaseNotes):
				case nameof(CurrentInstanceViewModel.IsPageTypeSettings):
					UpdatePageType();
					break;
				case nameof(CurrentInstanceViewModel.IsGitRepository):
					NotifyIfChanged(ref isGitRepository, IsGitRepository, nameof(IsGitRepository));
					NotifyIfChanged(ref canExecuteGitAction, CanExecuteGitAction, nameof(CanExecuteGitAction));
					break;
			}
		}

		private void ToolbarViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			switch (e.PropertyName)
			{
				case nameof(NavigationToolbarViewModel.CanGoBack):
					NotifyIfChanged(ref canGoBack, CanGoBack, nameof(CanGoBack));
					break;
				case nameof(NavigationToolbarViewModel.CanGoForward):
					NotifyIfChanged(ref canGoForward, CanGoForward, nameof(CanGoForward));
					break;
				case nameof(NavigationToolbarViewModel.CanNavigateToParent):
					NotifyIfChanged(ref canNavigateToParent, CanNavigateToParent, nameof(CanNavigateToParent));
					break;
				case nameof(NavigationToolbarViewModel.HasItem):
					NotifyIfChanged(ref hasItem, HasItem, nameof(HasItem));
					break;
				case nameof(NavigationToolbarViewModel.CanRefresh):
					NotifyIfChanged(ref canRefresh, CanRefresh, nameof(CanRefresh));
					break;
				case nameof(NavigationToolbarViewModel.SelectedItems):
					UpdateSelectedItems();
					break;
			}
		}

		private void FilesystemViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			switch (e.PropertyName)
			{
				case nameof(ShellViewModel.CurrentFolder):
					NotifyIfChanged(ref folder, Folder, nameof(Folder));
					break;
				case nameof(ShellViewModel.SolutionFilePath):
					NotifyIfChanged(ref solutionFilePath, SolutionFilePath, nameof(SolutionFilePath));
					break;
			}
		}

		private void Update()
		{
			UpdatePageType();
			UpdateSelectedItems();

			NotifyIfChanged(ref pageLayoutType, PageLayoutType, nameof(PageLayoutType));
			NotifyIfChanged(ref hasItem, HasItem, nameof(HasItem));
			NotifyIfChanged(ref canGoBack, CanGoBack, nameof(CanGoBack));
			NotifyIfChanged(ref canGoForward, CanGoForward, nameof(CanGoForward));
			NotifyIfChanged(ref canNavigateToParent, CanNavigateToParent, nameof(CanNavigateToParent));
			NotifyIfChanged(ref canRefresh, CanRefresh, nameof(CanRefresh));
			NotifyIfChanged(ref isMultiPaneAvailable, IsMultiPaneAvailable, nameof(IsMultiPaneAvailable));
			NotifyIfChanged(ref isMultiPaneActive, IsMultiPaneActive, nameof(IsMultiPaneActive));
			NotifyIfChanged(ref isGitRepository, IsGitRepository, nameof(IsGitRepository));
			NotifyIfChanged(ref canExecuteGitAction, CanExecuteGitAction, nameof(CanExecuteGitAction));
			NotifyIfChanged(ref solutionFilePath, SolutionFilePath, nameof(SolutionFilePath));
		}

		private void NotifyIfChanged<T>(ref T lastValue, T currentValue, string propertyName)
		{
			if (!EqualityComparer<T>.Default.Equals(lastValue, currentValue))
			{
				lastValue = currentValue;
				OnPropertyChanged(propertyName);
			}
		}

		private void UpdatePageType()
		{
			var type = ShellPage?.InstanceViewModel switch
			{
				null => ContentPageTypes.None,
				{ IsPageTypeNotHome: false } => ContentPageTypes.Home,
				{ IsPageTypeReleaseNotes: true } => ContentPageTypes.ReleaseNotes,
				{ IsPageTypeRecycleBin: true } => ContentPageTypes.RecycleBin,
				{ IsPageTypeZipFolder: true } => ContentPageTypes.ZipFolder,
				{ IsPageTypeFtp: true } => ContentPageTypes.Ftp,
				{ IsPageTypeLibrary: true } => ContentPageTypes.Library,
				{ IsPageTypeCloudDrive: true } => ContentPageTypes.CloudDrive,
				{ IsPageTypeMtpDevice: true } => ContentPageTypes.MtpDevice,
				{ IsPageTypeSearchResults: true } => ContentPageTypes.SearchResults,
				{ IsPageTypeSettings: true } => ContentPageTypes.Settings,
				_ => ContentPageTypes.Folder,
			};
			SetProperty(ref pageType, type, nameof(PageType));
			NotifyIfChanged(ref canCreateItem, CanCreateItem, nameof(CanCreateItem));
		}

		private void UpdateSelectedItems()
		{
			bool oldHasSelection = HasSelection;
			ListedItem? oldSelectedItem = SelectedItem;

			var rawItems = ShellPage?.ToolbarViewModel?.SelectedItems;
			IReadOnlyList<ListedItem> items = rawItems is { Count: > 0 } ? rawItems.AsReadOnly() : emptyItems;
			if (SetProperty(ref selectedItems, items, nameof(SelectedItems)))
			{
				if (HasSelection != oldHasSelection)
					OnPropertyChanged(nameof(HasSelection));
				if (SelectedItem != oldSelectedItem)
					OnPropertyChanged(nameof(SelectedItem));
			}
		}

		private bool GetCanCreateItem()
		{
			return ShellPage is not null &&
				pageType is not ContentPageTypes.None
				and not ContentPageTypes.Home
				and not ContentPageTypes.RecycleBin
				and not ContentPageTypes.ZipFolder
				and not ContentPageTypes.SearchResults
				and not ContentPageTypes.MtpDevice
				and not ContentPageTypes.ReleaseNotes
				and not ContentPageTypes.Settings;
		}
	}
}
