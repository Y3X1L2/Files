// Copyright (c) Files Community
// Licensed under the MIT License.

using CommunityToolkit.WinUI;
using Files.App.Controls;
using Files.App.UserControls.Selection;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using WinRT;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using SortDirection = Files.App.Data.Enums.SortDirection;

namespace Files.App.Views.Layouts
{
	/// <summary>
	/// Represents the browser page of Details View
	/// </summary>
	[WinRT.GeneratedBindableCustomProperty([nameof(RowHeight), nameof(ColumnsViewModel), nameof(MaxWidthForRenameTextbox)], [])]
	public sealed partial class DetailsLayoutPage : BaseGroupableLayoutPage
	{
		// Constants

		private const int TAG_TEXT_BLOCK = 1;

		// Fields

		private readonly IDateTimeFormatter dateTimeFormatter = Ioc.Default.GetRequiredService<IDateTimeFormatter>();
		private ListedItem? _nextItemToSelect;

		/// <summary>
		/// This reference is used to prevent unnecessary icon reloading by only reloading icons when their
		/// size changes, even if the layout size changes (since some layout sizes share the same icon size).
		/// </summary>
		private uint currentIconSize;
		private DetailsViewSizeKind? itemContainerSize;

		private DispatcherQueueTimer? _autoFitColumnsTimer;
		private NavigationArguments? _pendingParentLayout;
		private bool _isZoomViewChangeHooked;
		private InputSystemCursor? _sizeWestEastCursor;
		private SortOption? _lastSortOption;
		private SortDirection? _lastSortDirection;

		// Properties

		protected override ListViewBase ListViewBase => FileList;
		protected override SemanticZoom RootZoom => RootGridZoom;

		[DynamicWindowsRuntimeCast(typeof(ItemsStackPanel))]
		protected override (int First, int Last) GetVisibleIndexRange()
			=> FileList.ItemsPanelRoot is ItemsStackPanel panel ? (panel.FirstVisibleIndex, panel.LastVisibleIndex) : (-1, -1);

		public ColumnsViewModel ColumnsViewModel { get; } = new();

		private RelayCommand<string>? UpdateSortOptionsCommand { get; set; }

		public ScrollViewer? ContentScroller { get; private set; }

		private double maxWidthForRenameTextbox;
		public double MaxWidthForRenameTextbox
		{
			get => maxWidthForRenameTextbox;
			set
			{
				if (value != maxWidthForRenameTextbox)
				{
					maxWidthForRenameTextbox = value;
					NotifyPropertyChanged(nameof(MaxWidthForRenameTextbox));
				}
			}
		}

		/// <summary>
		/// Row height for items in the Details View
		/// </summary>
		public int RowHeight
		{
			get => LayoutSizeKindHelper.GetDetailsViewRowHeight((DetailsViewSizeKind)UserSettingsService.LayoutSettingsService.DetailsViewSize);
		}


		// Constructor

		public DetailsLayoutPage() : base()
		{
			InitializeComponent();
			DataContext = this;
			var selectionRectangle = RectangleSelection.Create(FileList, SelectionRectangle, FileList_SelectionChanged);
			selectionRectangle.SelectionStarted += SelectionRectangle_SelectionStarted;
			selectionRectangle.SelectionEnded += SelectionRectangle_SelectionEnded;

			UpdateSortOptionsCommand = new RelayCommand<string>(x =>
			{
				if (!Enum.TryParse<SortOption>(x, out var val))
					return;
				var folderSettings = FolderSettings
					?? throw new InvalidOperationException("The details layout does not have folder settings.");
				if (folderSettings.DirectorySortOption == val)
				{
					folderSettings.DirectorySortDirection = (SortDirection)(((int)folderSettings.DirectorySortDirection + 1) % 2);
				}
				else
				{
					folderSettings.DirectorySortOption = val;
					folderSettings.DirectorySortDirection = SortDirection.Ascending;
				}
			});
		}

		// Methods

		protected override void ItemManipulationModel_ScrollIntoViewInvoked(object? sender, ListedItem e)
		{
			FileList.ScrollIntoView(e);
			ContentScroller?.ChangeView(null, FileList.Items.IndexOf(e) * RowHeight, null, true); // Scroll to index * item height
		}

		protected override void ItemManipulationModel_ScrollToTopInvoked(object? sender, EventArgs e)
		{
			ContentScroller?.ChangeView(null, 0, null, true);
		}

		[DynamicWindowsRuntimeCast(typeof(ListViewItem))]
		protected override void ItemManipulationModel_FocusSelectedItemsInvoked(object? sender, EventArgs e)
		{
			if (SelectedItems?.Any() ?? false)
			{
				FileList.ScrollIntoView(SelectedItems.Last());
				ContentScroller?.ChangeView(null, FileList.Items.IndexOf(SelectedItems.Last()) * RowHeight, null, false);
				(FileList.ContainerFromItem(SelectedItems.Last()) as ListViewItem)?.Focus(FocusState.Keyboard);
			}
		}

		protected override void ItemManipulationModel_AddSelectedItemInvoked(object? sender, ListedItem e)
		{
			if (NextRenameIndex != 0)
			{
				_nextItemToSelect = e;
				FileList.LayoutUpdated += FileList_LayoutUpdated;
			}
			else if (FileList?.Items.Contains(e) ?? false)
				FileList!.SelectedItems.Add(e);
		}

		protected override void ItemManipulationModel_RemoveSelectedItemInvoked(object? sender, ListedItem e)
		{
			if (FileList?.Items.Contains(e) ?? false)
				FileList.SelectedItems.Remove(e);
		}

		protected override void OnNavigatedTo(NavigationEventArgs eventArgs)
		{
			if (eventArgs.Parameter is NavigationArguments navArgs)
				navArgs.FocusOnNavigation = true;

			base.OnNavigatedTo(eventArgs);

			var parentShellPage = ParentShellPageInstance
				?? throw new InvalidOperationException("The details layout must be associated with a shell page.");
			var shellViewModel = parentShellPage.GetRequiredShellViewModel();
			var folderSettings = FolderSettings
				?? throw new InvalidOperationException("The details layout requires folder settings.");

			ApplyDirectoryColumns(shellViewModel);
			UpdateSelectAllCheckboxState();

			folderSettings.LayoutModeChangeRequested += FolderSettings_LayoutModeChangeRequested;
			folderSettings.SortDirectionPreferenceUpdated += FolderSettings_SortDirectionPreferenceUpdated;
			folderSettings.SortOptionPreferenceUpdated += FolderSettings_SortOptionPreferenceUpdated;
			shellViewModel.PageTypeUpdated += FilesystemViewModel_PageTypeUpdated;
			shellViewModel.ItemLoadStatusChanged += ShellViewModel_ItemLoadStatusChanged;
			UserSettingsService.LayoutSettingsService.PropertyChanged += LayoutSettingsService_PropertyChanged;
			FolderDisplaySettings.PropertyChanged += FolderDisplaySettings_PropertyChanged;
			FileList.Items.VectorChanged += FileListItems_VectorChanged;

			var parameters = (NavigationArguments)eventArgs.Parameter;
			if (parameters.IsLayoutSwitch)
				_ = ReloadItemIconsAsync();

			FilesystemViewModel_PageTypeUpdated(null, new PageTypeUpdatedEventArgs()
			{
				IsTypeCloudDrive = InstanceViewModel?.IsPageTypeCloudDrive ?? false,
				IsTypeRecycleBin = InstanceViewModel?.IsPageTypeRecycleBin ?? false,
				IsTypeGitRepository = InstanceViewModel?.IsGitRepository ?? false,
				IsTypeSearchResults = InstanceViewModel?.IsPageTypeSearchResults ?? false
			});

			RootGrid_SizeChanged(null, null);

			SetItemContainerStyle();
		}

		internal override async Task NavigateToDirectoryInPlaceAsync(NavigationArguments args, bool isParentNavigation = false)
		{
			args.FocusOnNavigation = true;
			_pendingParentLayout = isParentNavigation ? args : null;
			_autoFitColumnsTimer?.Stop();
			await LoadFolderInPlaceAsync(args);
			if (CurrentNavigationArguments != args)
				return;

			ApplyDirectoryColumns(ParentShellPageInstance!.GetRequiredShellViewModel());
		}

		private void ApplyDirectoryColumns(ShellViewModel shellViewModel)
		{
			currentIconSize = LayoutSizeKindHelper.GetIconSize(FolderLayoutModes.DetailsView);
			var iconLength = new GridLength(currentIconSize + 4);
			if (ColumnsViewModel.IconColumn.UserLength != iconLength)
				ColumnsViewModel.IconColumn.UserLength = iconLength;

			if (FolderSettings?.ColumnsViewModel is { } sourceColumns)
			{
				// Don't assign the columns view model directly, instead update each property individually.
				// This is done to workaround a bug where CsWinRT doesn't properly track the memory of the object so that
				// an invalid memory access can occur when the object is moved.
				// See https://github.com/microsoft/CsWinRT/issues/1834.
				// Skip unchanged values and keep page-type IsHidden state owned by FilesystemViewModel_PageTypeUpdated.
				UpdateColumnIfChanged(ColumnsViewModel.DateCreatedColumn, sourceColumns.DateCreatedColumn);
				UpdateColumnIfChanged(ColumnsViewModel.DateDeletedColumn, sourceColumns.DateDeletedColumn);
				UpdateColumnIfChanged(ColumnsViewModel.DateModifiedColumn, sourceColumns.DateModifiedColumn);
				UpdateColumnIfChanged(ColumnsViewModel.ItemTypeColumn, sourceColumns.ItemTypeColumn);
				UpdateColumnIfChanged(ColumnsViewModel.NameColumn, sourceColumns.NameColumn);
				UpdateColumnIfChanged(ColumnsViewModel.PathColumn, sourceColumns.PathColumn);
				UpdateColumnIfChanged(ColumnsViewModel.OriginalPathColumn, sourceColumns.OriginalPathColumn);
				UpdateColumnIfChanged(ColumnsViewModel.SizeColumn, sourceColumns.SizeColumn);
				UpdateColumnIfChanged(ColumnsViewModel.StatusColumn, sourceColumns.StatusColumn);
				UpdateColumnIfChanged(ColumnsViewModel.TagColumn, sourceColumns.TagColumn);
				UpdateColumnIfChanged(ColumnsViewModel.GitStatusColumn, sourceColumns.GitStatusColumn);
				UpdateColumnIfChanged(ColumnsViewModel.GitLastCommitDateColumn, sourceColumns.GitLastCommitDateColumn);
				UpdateColumnIfChanged(ColumnsViewModel.GitLastCommitMessageColumn, sourceColumns.GitLastCommitMessageColumn);
				UpdateColumnIfChanged(ColumnsViewModel.GitCommitAuthorColumn, sourceColumns.GitCommitAuthorColumn);
				UpdateColumnIfChanged(ColumnsViewModel.GitLastCommitShaColumn, sourceColumns.GitLastCommitShaColumn);
			}

			var enabledGitProperties = GetEnabledGitProperties(ColumnsViewModel);
			if (shellViewModel.EnabledGitProperties != enabledGitProperties)
				shellViewModel.EnabledGitProperties = enabledGitProperties;
		}

		private static void UpdateColumnIfChanged(DetailsLayoutColumnItem target, DetailsLayoutColumnItem source)
		{
			if (target.NormalMaxLength != source.NormalMaxLength)
				target.NormalMaxLength = source.NormalMaxLength;
			if (target.UserCollapsed != source.UserCollapsed)
				target.UserCollapsed = source.UserCollapsed;
			if (target.IsResizable != source.IsResizable)
				target.IsResizable = source.IsResizable;
			if (target.NormalMinLength != source.NormalMinLength)
				target.NormalMinLength = source.NormalMinLength;
			if (target.UserLength != source.UserLength)
				target.UserLength = source.UserLength;
		}

		protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
		{
			_pendingParentLayout = null;
			base.OnNavigatingFrom(e);
			var folderSettings = FolderSettings
				?? throw new InvalidOperationException("The details layout does not have folder settings.");
			folderSettings.LayoutModeChangeRequested -= FolderSettings_LayoutModeChangeRequested;
			folderSettings.SortDirectionPreferenceUpdated -= FolderSettings_SortDirectionPreferenceUpdated;
			folderSettings.SortOptionPreferenceUpdated -= FolderSettings_SortOptionPreferenceUpdated;
			var shellViewModel = ParentShellPageInstance.GetRequiredShellViewModel();
			shellViewModel.PageTypeUpdated -= FilesystemViewModel_PageTypeUpdated;
			shellViewModel.ItemLoadStatusChanged -= ShellViewModel_ItemLoadStatusChanged;
			UserSettingsService.LayoutSettingsService.PropertyChanged -= LayoutSettingsService_PropertyChanged;
			FolderDisplaySettings.PropertyChanged -= FolderDisplaySettings_PropertyChanged;
			ResetCheckboxVisualStates();
			FileList.Items.VectorChanged -= FileListItems_VectorChanged;
			_autoFitColumnsTimer?.Stop();
		}

		public override void Dispose()
		{
			_pendingParentLayout = null;
			Bindings.StopTracking();
			if (_isZoomViewChangeHooked)
			{
				RootGridZoom.ViewChangeStarted -= RootGridZoom_ViewChangeStarted;
				_isZoomViewChangeHooked = false;
			}
			if (FolderSettings is { } folderSettings)
			{
				folderSettings.LayoutModeChangeRequested -= FolderSettings_LayoutModeChangeRequested;
				folderSettings.SortDirectionPreferenceUpdated -= FolderSettings_SortDirectionPreferenceUpdated;
				folderSettings.SortOptionPreferenceUpdated -= FolderSettings_SortOptionPreferenceUpdated;
			}
			if (ParentShellPageInstance?.ShellViewModel is { } shellViewModel)
			{
				shellViewModel.PageTypeUpdated -= FilesystemViewModel_PageTypeUpdated;
				shellViewModel.ItemLoadStatusChanged -= ShellViewModel_ItemLoadStatusChanged;
			}
			UserSettingsService.LayoutSettingsService.PropertyChanged -= LayoutSettingsService_PropertyChanged;
			FolderDisplaySettings.PropertyChanged -= FolderDisplaySettings_PropertyChanged;
			ResetCheckboxVisualStates();
			FileList.Items.VectorChanged -= FileListItems_VectorChanged;
			_autoFitColumnsTimer?.Stop();
			base.Dispose();
		}

		private void LayoutSettingsService_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName == nameof(ILayoutSettingsService.DetailsViewSize))
			{
				// Get current scroll position
				var previousOffset = ContentScroller?.VerticalOffset;

				NotifyPropertyChanged(nameof(RowHeight));

				// Update the container style to match the item size
				SetItemContainerStyle();

				// Restore correct scroll position
				ContentScroller?.ChangeView(null, previousOffset, null);

				// Check if icons need to be reloaded
				var newIconSize = LayoutSizeKindHelper.GetIconSize(FolderLayoutModes.DetailsView);
				if (newIconSize != currentIconSize)
				{
					currentIconSize = newIconSize;
					_ = ReloadItemIconsAsync();
				}
			}
			else
			{
				var settings = sender as ILayoutSettingsService;
				var isDefaultPath = FolderSettings?.IsPathUsingDefaultLayout(ParentShellPageInstance?.ShellViewModel?.CurrentFolder?.ItemPath);
				if (settings is not null && (isDefaultPath ?? true))
				{
					switch (e.PropertyName)
					{
						case nameof(ILayoutSettingsService.ShowFileTagColumn):
							ColumnsViewModel.TagColumn.UserCollapsed = !settings.ShowFileTagColumn;
							break;
						case nameof(ILayoutSettingsService.ShowSizeColumn):
							ColumnsViewModel.SizeColumn.UserCollapsed = !settings.ShowSizeColumn;
							break;
						case nameof(ILayoutSettingsService.ShowTypeColumn):
							ColumnsViewModel.ItemTypeColumn.UserCollapsed = !settings.ShowTypeColumn;
							break;
						case nameof(ILayoutSettingsService.ShowDateCreatedColumn):
							ColumnsViewModel.DateCreatedColumn.UserCollapsed = !settings.ShowDateCreatedColumn;
							break;
						case nameof(ILayoutSettingsService.ShowDateColumn):
							ColumnsViewModel.DateModifiedColumn.UserCollapsed = !settings.ShowDateColumn;
							break;
					}
				}
			}
		}

		/// <summary>
		/// Sets the item size and spacing
		/// </summary>
		private void SetItemContainerStyle()
		{
			var size = UserSettingsService.LayoutSettingsService.DetailsViewSize;
			if (itemContainerSize != size)
			{
				// Changing size still requires a style refresh, even when both sizes use the same style.
				FileList.ItemContainerStyle = size == DetailsViewSizeKind.Compact ? RegularItemContainerStyle : CompactItemContainerStyle;
				FileList.ItemContainerStyle = size == DetailsViewSizeKind.Compact ? CompactItemContainerStyle : RegularItemContainerStyle;
				itemContainerSize = size;
			}

			// Set the width of the icon column. The value is increased by 4px to account for icon overlays.
			var iconLength = new GridLength(LayoutSizeKindHelper.GetIconSize(FolderLayoutModes.DetailsView) + 4);
			if (ColumnsViewModel.IconColumn.UserLength != iconLength)
				ColumnsViewModel.IconColumn.UserLength = iconLength;

			// Compact rows use a -2px ItemContainer margin, so the header checkbox needs an extra
			// left offset to stay aligned with row checkboxes.
			var leftOffset = size == DetailsViewSizeKind.Compact ? -4 : 0;
			var checkboxMargin = new Thickness(leftOffset, 14, 0, 0);
			if (SelectAllCheckbox.Margin != checkboxMargin)
				SelectAllCheckbox.Margin = checkboxMargin;
		}

		private void FileList_LayoutUpdated(object? sender, object e)
		{
			FileList.LayoutUpdated -= FileList_LayoutUpdated;
			TryStartRenameNextItem(_nextItemToSelect!);
			_nextItemToSelect = null;
		}

		private void FolderSettings_SortOptionPreferenceUpdated(object? sender, SortOption e)
		{
			UpdateSortIndicator();
		}

		private void FolderSettings_SortDirectionPreferenceUpdated(object? sender, SortDirection e)
		{
			UpdateSortIndicator();
		}

		private void UpdateSortIndicator()
		{
			var folderSettings = FolderSettings
				?? throw new InvalidOperationException("The details layout does not have folder settings.");

			var sortOption = folderSettings.DirectorySortOption;
			var sortDirection = folderSettings.DirectorySortDirection;
			if (_lastSortOption == sortOption && _lastSortDirection == sortDirection)
				return;

			_lastSortOption = sortOption;
			_lastSortDirection = sortDirection;

			NameHeader.ColumnSortOption = sortOption == SortOption.Name ? sortDirection : null;
			TagHeader.ColumnSortOption = sortOption == SortOption.FileTag ? sortDirection : null;
			PathHeader.ColumnSortOption = sortOption == SortOption.Path ? sortDirection : null;
			OriginalPathHeader.ColumnSortOption = sortOption == SortOption.OriginalFolder ? sortDirection : null;
			DateDeletedHeader.ColumnSortOption = sortOption == SortOption.DateDeleted ? sortDirection : null;
			DateModifiedHeader.ColumnSortOption = sortOption == SortOption.DateModified ? sortDirection : null;
			DateCreatedHeader.ColumnSortOption = sortOption == SortOption.DateCreated ? sortDirection : null;
			FileTypeHeader.ColumnSortOption = sortOption == SortOption.FileType ? sortDirection : null;
			ItemSizeHeader.ColumnSortOption = sortOption == SortOption.Size ? sortDirection : null;
			SyncStatusHeader.ColumnSortOption = sortOption == SortOption.SyncStatus ? sortDirection : null;
		}

		private void FilesystemViewModel_PageTypeUpdated(object? sender, PageTypeUpdatedEventArgs e)
		{
			SetColumnVisibility(ColumnsViewModel.OriginalPathColumn, e.IsTypeRecycleBin);
			SetColumnVisibility(ColumnsViewModel.DateDeletedColumn, e.IsTypeRecycleBin);
			SetColumnVisibility(ColumnsViewModel.StatusColumn, e.IsTypeCloudDrive);

			var showGitColumns = e.IsTypeGitRepository && !e.IsTypeSearchResults;
			var gitVisibilityChanged =
				SetColumnVisibility(ColumnsViewModel.GitCommitAuthorColumn, showGitColumns) |
				SetColumnVisibility(ColumnsViewModel.GitLastCommitDateColumn, showGitColumns) |
				SetColumnVisibility(ColumnsViewModel.GitLastCommitMessageColumn, showGitColumns) |
				SetColumnVisibility(ColumnsViewModel.GitLastCommitShaColumn, showGitColumns) |
				SetColumnVisibility(ColumnsViewModel.GitStatusColumn, showGitColumns);

			SetColumnVisibility(ColumnsViewModel.PathColumn, e.IsTypeSearchResults);

			if (gitVisibilityChanged && ParentShellPageInstance?.ShellViewModel is { } shellViewModel)
			{
				var enabledGitProperties = GetEnabledGitProperties(ColumnsViewModel);
				if (shellViewModel.EnabledGitProperties != enabledGitProperties)
					shellViewModel.EnabledGitProperties = enabledGitProperties;
			}

			UpdateSortIndicator();
		}

		private static bool SetColumnVisibility(DetailsLayoutColumnItem column, bool visible)
		{
			if (column.IsHidden == !visible)
				return false;

			if (visible)
				column.Show();
			else
				column.Hide();

			return true;
		}

		private void FolderSettings_LayoutModeChangeRequested(object? sender, LayoutModeEventArgs e)
		{

		}

		protected override void OnSelectionChanged(SelectionChangedEventArgs e)
		{
			if (!FolderDisplaySettings.ShowCheckboxesWhenSelectingItems)
				return;

			foreach (var item in e.AddedItems)
				SetCheckboxSelectionState(item, isSelected: true);

			foreach (var item in e.RemovedItems)
				SetCheckboxSelectionState(item, isSelected: false);

			UpdateSelectAllCheckboxState();
		}

		private bool _suppressSelectAllCheckboxEvents;

		private void SelectAllCheckbox_Checked(object sender, RoutedEventArgs e)
		{
			if (_suppressSelectAllCheckboxEvents || !FolderDisplaySettings.ShowCheckboxesWhenSelectingItems)
				return;

			ItemManipulationModel.SelectAllItems();
		}

		private void SelectAllCheckbox_Unchecked(object sender, RoutedEventArgs e)
		{
			if (_suppressSelectAllCheckboxEvents || !FolderDisplaySettings.ShowCheckboxesWhenSelectingItems)
				return;

			ItemManipulationModel.ClearSelection();
		}

		private void UpdateSelectAllCheckboxState()
		{
			if (!FolderDisplaySettings.ShowCheckboxesWhenSelectingItems)
				return;

			var selectedCount = FileList.SelectedItems.Count;
			bool? newState = selectedCount == 0
				? false
				: selectedCount == FileList.Items.Count ? true : null;

			if (SelectAllCheckbox.IsChecked == newState)
				return;

			_suppressSelectAllCheckboxEvents = true;
			try
			{
				SelectAllCheckbox.IsChecked = newState;
			}
			finally
			{
				_suppressSelectAllCheckboxEvents = false;
			}
		}

		[DynamicWindowsRuntimeCast(typeof(ListViewItem))]
		[DynamicWindowsRuntimeCast(typeof(FrameworkElement))]
		[DynamicWindowsRuntimeCast(typeof(TextBox))]
		override public void StartRenameItem()
		{
			StartRenameItem("ItemNameTextBox");

			if (FileList.ContainerFromItem(RenamingItem) is not ListViewItem listViewItem)
				return;

			var textBox = renameTextBox
				?? (listViewItem.ContentTemplateRoot as FrameworkElement)?.FindName("ItemNameTextBox") as TextBox
				?? listViewItem.FindDescendant("ItemNameTextBox") as TextBox;
			if (textBox is null || textBox.FindParent<Grid>() is null)
				return;

			Grid.SetColumnSpan(textBox.FindParent<Grid>(), 8);
		}

		private void ItemNameTextBox_BeforeTextChanging(TextBox textBox, TextBoxBeforeTextChangingEventArgs args)
		{
			if (IsRenamingItem)
			{
				_ = ValidateItemNameInputTextAsync(textBox, args, (showError) =>
				{
					FileNameTeachingTip.Visibility = showError ? Visibility.Visible : Visibility.Collapsed;
					FileNameTeachingTip.IsOpen = showError;
				});
			}
		}

		[DynamicWindowsRuntimeCast(typeof(ListViewItem))]
		[DynamicWindowsRuntimeCast(typeof(TextBlock))]
		protected override void EndRename(TextBox textBox)
		{
			if (textBox is not null && textBox.FindParent<Grid>() is FrameworkElement parent)
				Grid.SetColumnSpan(parent, 1);

			ListViewItem? listViewItem = FileList.ContainerFromItem(RenamingItem) as ListViewItem;

			if (textBox is null || listViewItem is null)
			{
				// Navigating away, do nothing
			}
			else
			{
				TextBlock? textBlock = listViewItem.FindDescendant("ItemName") as TextBlock;
				textBox.Visibility = Visibility.Collapsed;
				textBlock!.Visibility = Visibility.Visible;
			}

			// Unsubscribe from events
			if (textBox is not null)
			{
				textBox!.LostFocus -= RenameTextBox_LostFocus;
				textBox.KeyDown -= RenameTextBox_KeyDown;
			}

			FileNameTeachingTip.IsOpen = false;
			IsRenamingItem = false;

			// Re-focus selected list item
			listViewItem?.Focus(FocusState.Programmatic);
		}

		[DynamicWindowsRuntimeCast(typeof(FrameworkElement))]
		[DynamicWindowsRuntimeCast(typeof(HyperlinkButton))]
		[DynamicWindowsRuntimeCast(typeof(ListViewItem))]
		protected override async void FileList_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
		{
			if (ParentShellPageInstance is null || IsRenamingItem)
				return;

			var ctrlPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
			var shiftPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
			var focusedElement = (FrameworkElement)FocusManager.GetFocusedElement(MainWindow.Instance.Content.XamlRoot);
			var isHeaderFocused = DependencyObjectHelpers.FindParent<DataGridHeader>(focusedElement) is not null;
			var isFooterFocused = focusedElement is HyperlinkButton;

			if (ctrlPressed && e.Key is VirtualKey.A)
			{
				e.Handled = true;

				var commands = Ioc.Default.GetRequiredService<ICommandManager>();
				var hotKey = new HotKey(Keys.A, KeyModifiers.Ctrl);

				await commands[hotKey].ExecuteAsync();
			}
			else if (e.Key == VirtualKey.Enter && !e.KeyStatus.IsMenuKeyDown)
			{
				e.Handled = true;

				if (ctrlPressed && !shiftPressed)
				{
					var folders = SelectedItems?.Where(file => file.PrimaryItemAttribute == StorageItemTypes.Folder);
					if (folders?.Any() ?? false)
					{
						foreach (ListedItem folder in folders)
							await NavigationHelpers.OpenPathInNewTab(folder.ItemPath);
					}
				}
				else if (ctrlPressed && shiftPressed)
				{
					var selectedFolders = SelectedItems?.Where(item => item.PrimaryItemAttribute == StorageItemTypes.Folder);
					if (selectedFolders?.Count() == 1)
					{
						NavigationHelpers.OpenInSecondaryPane(ParentShellPageInstance, selectedFolders.First());
					}
				}
				else if (!ctrlPressed && !shiftPressed)
				{
					if (SelectedItems?.Any() ?? false)
					{
						foreach (var selectedItem in SelectedItems)
							await OpenItem(selectedItem);
					}
				}
			}
			else if (e.Key == VirtualKey.Enter && e.KeyStatus.IsMenuKeyDown)
			{
				FilePropertiesHelpers.OpenPropertiesWindow(ParentShellPageInstance);
				e.Handled = true;
			}
			else if (e.Key == VirtualKey.Space)
			{
				e.Handled = true;
			}
			else if (e.KeyStatus.IsMenuKeyDown && (e.Key == VirtualKey.Left || e.Key == VirtualKey.Right || e.Key == VirtualKey.Up))
			{
				// Unfocus the GridView so keyboard shortcut can be handled
				Focus(FocusState.Pointer);
			}
			else if (e.KeyStatus.IsMenuKeyDown && shiftPressed && e.Key == VirtualKey.Add)
			{
				// Unfocus the ListView so keyboard shortcut can be handled (alt + shift + "+")
				Focus(FocusState.Pointer);
			}
			else if (e.Key == VirtualKey.Down)
			{
				// Focus the first item in the file list if Header header has focus,
				// or if there is only one item in the file list (#13774)
				if (isHeaderFocused || FileList.Items.Count == 1)
				{
					var selectIndex = FileList.SelectedIndex < 0 ? 0 : FileList.SelectedIndex;
					if (FileList.ContainerFromIndex(selectIndex) is ListViewItem item)
					{
						// Focus selected list item or first item
						item.Focus(FocusState.Programmatic);
						if (!IsItemSelected)
							FileList.SelectedIndex = 0;
						e.Handled = true;
					}
				}
			}
		}

		[DynamicWindowsRuntimeCast(typeof(ListViewItem))]
		protected override bool CanGetItemFromElement(object element)
			=> element is ListViewItem;

		private async Task ReloadItemIconsAsync()
		{
			if (ParentShellPageInstance is not { } parentShellPage)
				return;
			var shellViewModel = parentShellPage.GetRequiredShellViewModel();

			shellViewModel.CancelExtendedPropertiesLoading();
			var filesAndFolders = shellViewModel.FilesAndFolders.ToList();

			await Task.WhenAll(filesAndFolders.Select(listedItem =>
			{
				listedItem.ItemPropertiesInitialized = false;
				if (FileList.ContainerFromItem(listedItem) is not null)
					return shellViewModel.LoadExtendedItemPropertiesAsync(listedItem);
				else
					return Task.CompletedTask;
			}));

			if (shellViewModel.EnabledGitProperties is not GitProperties.None)
			{
				await Task.WhenAll(filesAndFolders.Select(item =>
				{
					if (item is IGitItem gitItem)
						return shellViewModel.LoadGitPropertiesAsync(gitItem);

					return Task.CompletedTask;
				}));
			}
		}

		[DynamicWindowsRuntimeCast(typeof(FrameworkElement))]
		[DynamicWindowsRuntimeCast(typeof(ListViewItem))]
		[DynamicWindowsRuntimeCast(typeof(TextBox))]
		[DynamicWindowsRuntimeCast(typeof(Rectangle))]
		[DynamicWindowsRuntimeCast(typeof(TextBlock))]
		private async void FileList_ItemTapped(object sender, TappedRoutedEventArgs e)
		{
			var clickedItem = e.OriginalSource as FrameworkElement;
			var ctrlPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
			var shiftPressed = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
			var item = clickedItem?.DataContext as ListedItem;
			if (item is null)
			{
				if (IsRenamingItem && RenamingItem is not null)
				{
					ListViewItem? listViewItem = FileList.ContainerFromItem(RenamingItem) as ListViewItem;
					if (listViewItem is not null)
					{
						var textBox = listViewItem.FindDescendant("ItemNameTextBox") as TextBox;
						if (textBox is not null)
							await CommitRenameAsync(textBox);
					}
				}
				else
				{
					// Clear selection when clicking empty area via touch
					// https://github.com/files-community/Files/issues/15051
					if (e.PointerDeviceType == PointerDeviceType.Touch)
						ItemManipulationModel.ClearSelection();
				}
				return;
			}

			// Skip code if the control or shift key is pressed or if the user is using multiselect
			if
			(
				ctrlPressed ||
				shiftPressed ||
				clickedItem is Microsoft.UI.Xaml.Shapes.Rectangle
			)
			{
				e.Handled = true;
				return;
			}

			// Check if the setting to open items with a single click is turned on
			if ((item.PrimaryItemAttribute is StorageItemTypes.File && UserSettingsService.FoldersSettingsService.OpenFilesWithSingleClick.ShouldOpenWithSingleClick(e.PointerDeviceType)) ||
				(item.PrimaryItemAttribute is StorageItemTypes.Folder && UserSettingsService.FoldersSettingsService.OpenFoldersWithSingleClick.ShouldOpenWithSingleClick(e.PointerDeviceType)))
			{
				ResetRenameDoubleClick();
				await Commands.OpenItem.ExecuteAsync();
			}
			else
			{
				if (IsWithinRenameDoubleClickWindow && item == RenamingItem)
				{
					// A tap this soon after the tap that started renaming is the second click of a double click
					CancelRenameOnDoubleClick(item);
					ResetRenameDoubleClick();
					await OpenItem(item);
				}
				else if (clickedItem is TextBlock && ((TextBlock)clickedItem).Name == "ItemName")
				{
					CheckRenameDoubleClick(clickedItem.DataContext);
				}
				else if (IsRenamingItem && RenamingItem is not null)
				{
					ListViewItem? listViewItem = FileList.ContainerFromItem(RenamingItem) as ListViewItem;
					if (listViewItem is not null)
					{
						var textBox = listViewItem.FindDescendant("ItemNameTextBox") as TextBox;
						if (textBox is not null)
							await CommitRenameAsync(textBox);
					}
				}
			}
		}

		private async Task OpenItem(ListedItem item)
		{
			if (!Commands.OpenItem.IsExecutable)
			{
				// Fallback if the command is not executable. It occurs only when search is performed from the columns view.
				if (ParentShellPageInstance is not { } parentShellPage)
					throw new InvalidOperationException("The details layout does not have a parent shell page.");

				var itemType = item.PrimaryItemAttribute == StorageItemTypes.Folder ? FilesystemItemType.Directory : FilesystemItemType.File;
				await NavigationHelpers.OpenPath(item.ItemPath!, parentShellPage, itemType);
			}
			else
			{
				await Commands.OpenItem.ExecuteAsync();
			}
		}

		[DynamicWindowsRuntimeCast(typeof(FrameworkElement))]
		[DynamicWindowsRuntimeCast(typeof(ListView))]
		private async void FileList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
		{
			// Skip opening selected items if the double tap doesn't capture an item
			var originalElement = e.OriginalSource as FrameworkElement;
			var dataContext = originalElement?.DataContext;

			// Try to get the item from DataContext or from sender (ListView)
			ListedItem? item = dataContext as ListedItem;
			if (item == null && sender is ListView listView && listView.SelectedItem is ListedItem selectedItem)
				item = selectedItem;

			CancelRenameOnDoubleClick(item);

			if (item != null && item.PrimaryItemAttribute == StorageItemTypes.File && !UserSettingsService.FoldersSettingsService.OpenFilesWithSingleClick.ShouldOpenWithSingleClick(e.PointerDeviceType))
				await OpenItem(item);
			else if (item != null && item.PrimaryItemAttribute == StorageItemTypes.Folder && !UserSettingsService.FoldersSettingsService.OpenFoldersWithSingleClick.ShouldOpenWithSingleClick(e.PointerDeviceType))
				await OpenItem(item);
			else if (item == null && UserSettingsService.FoldersSettingsService.DoubleClickToGoUp)
				await Commands.NavigateUp.ExecuteAsync();

			ResetRenameDoubleClick();
		}

		private void Grid_PointerPressed(object sender, PointerRoutedEventArgs e)
		{
			// This prevents the drag selection rectangle from appearing when resizing the columns
			e.Handled = true;
		}

		private void GridSplitter_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
		{
			UpdateColumnLayout();
		}

		private void GridSplitter_PreviewKeyUp(object sender, KeyRoutedEventArgs e)
		{
			if (e.Key == VirtualKey.Left || e.Key == VirtualKey.Right)
			{
				UpdateColumnLayout();
				var folderSettings = FolderSettings
					?? throw new InvalidOperationException("The details layout does not have folder settings.");
				folderSettings.ColumnsViewModel = ColumnsViewModel;
			}
		}

		private void UpdateColumnLayout()
		{
			ColumnsViewModel.IconColumn.UserLength = Column2.Width;
			ColumnsViewModel.NameColumn.UserLength = Column3.Width;

			// Git
			ColumnsViewModel.GitStatusColumn.UserLength = GitStatusColumnDefinition.Width;
			ColumnsViewModel.GitLastCommitDateColumn.UserLength = GitLastCommitDateColumnDefinition.Width;
			ColumnsViewModel.GitLastCommitMessageColumn.UserLength = GitLastCommitMessageColumnDefinition.Width;
			ColumnsViewModel.GitCommitAuthorColumn.UserLength = GitCommitAuthorColumnDefinition.Width;
			ColumnsViewModel.GitLastCommitShaColumn.UserLength = GitLastCommitShaColumnDefinition.Width;

			ColumnsViewModel.TagColumn.UserLength = Column4.Width;
			ColumnsViewModel.PathColumn.UserLength = Column5.Width;
			ColumnsViewModel.OriginalPathColumn.UserLength = Column6.Width;
			ColumnsViewModel.DateDeletedColumn.UserLength = Column7.Width;
			ColumnsViewModel.DateModifiedColumn.UserLength = Column8.Width;
			ColumnsViewModel.DateCreatedColumn.UserLength = Column9.Width;
			ColumnsViewModel.ItemTypeColumn.UserLength = Column10.Width;
			ColumnsViewModel.SizeColumn.UserLength = Column11.Width;
			ColumnsViewModel.StatusColumn.UserLength = Column12.Width;
		}

		private void RootGrid_SizeChanged(object? sender, SizeChangedEventArgs? e)
		{
			MaxWidthForRenameTextbox = Math.Max(0, RootGrid.ActualWidth - 80);
		}

		private void GridSplitter_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
		{
			this.ChangeCursor(_sizeWestEastCursor ??= InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
		}

		private void GridSplitter_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
		{
			var folderSettings = FolderSettings
				?? throw new InvalidOperationException("The details layout does not have folder settings.");
			folderSettings.ColumnsViewModel = ColumnsViewModel;
			this.ChangeCursor(InputSystemCursor.Create(InputSystemCursorShape.Arrow));
		}

		[DynamicWindowsRuntimeCast(typeof(UIElement))]
		private void GridSplitter_Loaded(object sender, RoutedEventArgs e)
		{
			(sender as UIElement)?.ChangeCursor(_sizeWestEastCursor ??= InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast));
		}

		private void ToggleMenuFlyoutItem_Click(object sender, RoutedEventArgs e)
		{
			var folderSettings = FolderSettings
				?? throw new InvalidOperationException("The details layout does not have folder settings.");
			folderSettings.ColumnsViewModel = ColumnsViewModel;
			var shellViewModel = ParentShellPageInstance.GetRequiredShellViewModel();
			shellViewModel.EnabledGitProperties = GetEnabledGitProperties(ColumnsViewModel);
		}

		private void GridSplitter_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
		{
			var columnToResize = Grid.GetColumn(sender as Files.App.Controls.GridSplitter) / 2 + 1;
			ResizeColumnToFit(columnToResize, persistSettings: true);

			e.Handled = true;
		}

		private void SizeAllColumnsToFit_Click(object sender, RoutedEventArgs e)
		{
			_ = Commands.AutoFitColumns.ExecuteAsync();
		}

		public void AutoFitColumns()
		{
			if (FileList.Items.Count == 0)
				return;

			bool anyResized = false;
			for (int columnIndex = 2; columnIndex <= 16; columnIndex++)
				anyResized |= ResizeColumnToFit(columnIndex, persistSettings: false);

			if (anyResized)
			{
				var folderSettings = FolderSettings
					?? throw new InvalidOperationException("The details layout does not have folder settings.");
				folderSettings.ColumnsViewModel = ColumnsViewModel;
			}
		}

		private void AutoFitColumnsIfEnabled()
		{
			if (!UserSettingsService.LayoutSettingsService.AutoSizeColumnsInDetailsLayout)
				return;

			// Trailing debounce so bursts of item adds and extended-property updates during a folder load collapse into one resize.
			_autoFitColumnsTimer ??= DispatcherQueue.CreateTimer();
			_autoFitColumnsTimer.Debounce(
				() => _ = Commands.AutoFitColumns.ExecuteAsync(),
				TimeSpan.FromMilliseconds(250));
		}

		private void ShellViewModel_ItemLoadStatusChanged(object? sender, ItemLoadStatusChangedEventArgs e)
		{
			if (e.Status == ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete)
				AutoFitColumnsIfEnabled();
		}

		private void FileListItems_VectorChanged(IObservableVector<object> sender, IVectorChangedEventArgs e)
		{
			if (_pendingParentLayout is { } navigation &&
				ReferenceEquals(CurrentNavigationArguments, navigation) &&
				e.CollectionChange is CollectionChange.ItemInserted or CollectionChange.Reset &&
				sender.Count > 0)
			{
				_pendingParentLayout = null;
				if (sender.Count <= 16)
				{
					// Materialize a small parent listing in this dispatcher turn. Wait until the
					// collection notification has returned before asking WinUI to lay it out.
					DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
						TryMaterializePendingParentLayout(navigation));
				}
			}

			AutoFitColumnsIfEnabled();
		}

		[DynamicWindowsRuntimeCast(typeof(SelectorItem))]
		private void TryMaterializePendingParentLayout(NavigationArguments navigation)
		{
			if (!ReferenceEquals(CurrentNavigationArguments, navigation) || !IsLoaded ||
				ParentShellPageInstance is not { IsCurrentInstance: true, IsCurrentPane: true, ShellViewModel.FilesAndFolders.IsGrouped: false } ||
				FileList.Items.Count is 0 or > 16)
				return;

			if (FileList.ContainerFromIndex(0) is SelectorItem item && ReferenceEquals(item.Content, FileList.Items[0]))
				return;

			FileList.UpdateLayout();
		}

		protected override async Task CommitRenameAsync(TextBox textBox)
		{
			await base.CommitRenameAsync(textBox);
			AutoFitColumnsIfEnabled();
		}

		private DetailsLayoutColumnItem? GetColumnItem(int columnIndex) => columnIndex switch
		{
			2 => ColumnsViewModel.NameColumn,
			3 => ColumnsViewModel.GitStatusColumn,
			4 => ColumnsViewModel.GitLastCommitDateColumn,
			5 => ColumnsViewModel.GitLastCommitMessageColumn,
			6 => ColumnsViewModel.GitCommitAuthorColumn,
			7 => ColumnsViewModel.GitLastCommitShaColumn,
			8 => ColumnsViewModel.TagColumn,
			9 => ColumnsViewModel.PathColumn,
			10 => ColumnsViewModel.OriginalPathColumn,
			11 => ColumnsViewModel.DateDeletedColumn,
			12 => ColumnsViewModel.DateModifiedColumn,
			13 => ColumnsViewModel.DateCreatedColumn,
			14 => ColumnsViewModel.ItemTypeColumn,
			15 => ColumnsViewModel.SizeColumn,
			16 => ColumnsViewModel.StatusColumn,
			_ => null,
		};

		private bool ResizeColumnToFit(int columnToResize, bool persistSettings = true)
		{
			if (FileList.Items.Count == 0)
				return false;

			var column = GetColumnItem(columnToResize);
			if (column is null || column.IsHidden || column.UserCollapsed)
				return false;

			var maxItemLength = columnToResize switch
			{
				2 => FileList.Items.Cast<ListedItem>().Select(x => x.Name?.Length ?? 0).Max(), // file name column
				4 => FileList.Items.Cast<ListedItem>().Select(x => (x as IGitItem)?.GitLastCommitDateHumanized?.Length ?? 0).Max(), // git
				5 => FileList.Items.Cast<ListedItem>().Select(x => (x as IGitItem)?.GitLastCommitMessage?.Length ?? 0).Max(), // git
				6 => FileList.Items.Cast<ListedItem>().Select(x => (x as IGitItem)?.GitLastCommitAuthor?.Length ?? 0).Max(), // git
				7 => FileList.Items.Cast<ListedItem>().Select(x => (x as IGitItem)?.GitLastCommitSha?.Length ?? 0).Max(), // git
				8 => FileList.Items.Cast<ListedItem>().Select(x => x.FileTagsUI?.Sum(x => x?.Name?.Length ?? 0) ?? 0).Max(), // file tag column
				9 => FileList.Items.Cast<ListedItem>().Select(x => x.ItemPath?.Length ?? 0).Max(), // path column
				10 => FileList.Items.Cast<ListedItem>().Select(x => (x as RecycleBinItem)?.ItemOriginalPath?.Length ?? 0).Max(), // original path column
				11 => FileList.Items.Cast<ListedItem>().Max(x => x is RecycleBinItem item ? dateTimeFormatter.ToShortLabel(item.ItemDateDeletedReal).Length : 0),
				12 => FileList.Items.Cast<ListedItem>().Max(x => dateTimeFormatter.ToShortLabel(x.ItemDateModifiedReal).Length),
				13 => FileList.Items.Cast<ListedItem>().Max(x => dateTimeFormatter.ToShortLabel(x.ItemDateCreatedReal).Length),
				14 => FileList.Items.Cast<ListedItem>().Select(x => x.ItemType?.Length ?? 0).Max(), // item type column
				15 => FileList.Items.Cast<ListedItem>().Select(x => x.FileSize?.Length ?? 0).Max(), // item size column
				_ => 20 // cloud status column
			};

			if (maxItemLength == 0)
				return false;

			var columnSizeToFit = MeasureColumnEstimate(columnToResize, 5, maxItemLength);

			if (columnSizeToFit > 1)
			{
				if (columnToResize == 2) // file name column
					columnSizeToFit += 20;

				var minFitLength = Math.Max(columnSizeToFit, column.NormalMinLength);
				var maxFitLength = Math.Min(minFitLength + 36, column.NormalMaxLength); // 36 to account for SortIcon & padding

				column.UserLength = new GridLength(maxFitLength, GridUnitType.Pixel);

				if (persistSettings)
				{
					var folderSettings = FolderSettings
						?? throw new InvalidOperationException("The details layout does not have folder settings.");
					folderSettings.ColumnsViewModel = ColumnsViewModel;
				}

				return true;
			}

			return false;
		}

		private double MeasureColumnEstimate(int columnIndex, int measureItemsCount, int maxItemLength)
		{
			if (columnIndex == 15) // sync status
				return maxItemLength;

			if (columnIndex == 8) // file tag
				return MeasureTagColumnEstimate(columnIndex);

			return MeasureTextColumnEstimate(columnIndex, measureItemsCount, maxItemLength);
		}

		private double MeasureTagColumnEstimate(int columnIndex)
		{
			var grids = DependencyObjectHelpers
				.FindChildren<Grid>(FileList.ItemsPanelRoot)
				.Where(grid => IsCorrectColumn(grid, columnIndex));

			// Get the list of stack panels with the most letters
			var stackPanels = grids
				.Select(DependencyObjectHelpers.FindChildren<StackPanel>)
				.OrderByDescending(sps => sps.Select(sp => DependencyObjectHelpers.FindChildren<TextBlock>(sp).Select(tb => tb.Text.Length).Sum()).Sum())
				.FirstOrDefault()
				?.ToArray();

			if (stackPanels is null)
				return 0;

			var mesuredSize = stackPanels.Select(x =>
			{
				x.Measure(new Size(Double.PositiveInfinity, Double.PositiveInfinity));

				return x.DesiredSize.Width;
			}).Sum();

			if (stackPanels.Length >= 2)
				mesuredSize += 4 * (stackPanels.Length - 1); // The spacing between the tags

			return mesuredSize;
		}

		private double MeasureTextColumnEstimate(int columnIndex, int measureItemsCount, int maxItemLength)
		{
			var tbs = DependencyObjectHelpers
				.FindChildren<TextBlock>(FileList.ItemsPanelRoot)
				.Where(tb => IsCorrectColumn(tb, columnIndex));

			// heuristic: usually, text with more letters are wider than shorter text with wider letters
			// with this, we can calculate avg width using longest text(s) to avoid overshooting the width
			var widthPerLetter = tbs
				.OrderByDescending(x => x.Text.Length)
				.Where(tb => !string.IsNullOrEmpty(tb.Text))
				.Take(measureItemsCount)
				.Select(tb =>
				{
					var sampleTb = new TextBlock { Text = tb.Text, FontSize = tb.FontSize, FontFamily = tb.FontFamily };
					sampleTb.Measure(new Size(Double.PositiveInfinity, Double.PositiveInfinity));

					return sampleTb.DesiredSize.Width / Math.Max(1, tb.Text.Length);
				});

			if (!widthPerLetter.Any())
				return 0;

			// Take weighted avg between mean and max since width is an estimate
			var weightedAvg = (widthPerLetter.Average() + widthPerLetter.Max()) / 2;
			return weightedAvg * maxItemLength;
		}

		private bool IsCorrectColumn(FrameworkElement element, int columnIndex)
		{
			int columnIndexFromName = element.Name switch
			{
				"ItemName" => 2,
				"ItemGitStatusTextBlock" => 3,
				"ItemGitLastCommitDateTextBlock" => 4,
				"ItemGitLastCommitMessageTextBlock" => 5,
				"ItemGitCommitAuthorTextBlock" => 6,
				"ItemGitLastCommitShaTextBlock" => 7,
				"ItemTagGrid" => 8,
				"ItemPathTextBlock" => 9,
				"ItemOriginalPath" => 10,
				"ItemDateDeleted" => 11,
				"ItemDateModifiedTextBlock" => 12,
				"ItemDateCreatedTextBlock" => 13,
				"ItemTypeTextBlock" => 14,
				"ItemSize" => 15,
				"ItemStatus" => 16,
				_ => -1,
			};

			return columnIndexFromName != -1 && columnIndexFromName == columnIndex;
		}

		private void FileList_Loaded(object sender, RoutedEventArgs e)
		{
			ContentScroller = FileList.FindDescendant<ScrollViewer>(x => x.Name == "ScrollViewer");

			if (!_isZoomViewChangeHooked)
			{
				RootGridZoom.ViewChangeStarted += RootGridZoom_ViewChangeStarted;
				_isZoomViewChangeHooked = true;
			}
		}

		private void RootGridZoom_ViewChangeStarted(object sender, SemanticZoomViewChangedEventArgs args)
		{
			const double OffsetCorrection = 88; // HeaderGrid (40) + ListViewHeaderItem (44 + 4 margin)

			if (args.IsSourceZoomedInView || ContentScroller is not { } scroller)
				return;

			void OnZoomScrolled(object? s, ScrollViewerViewChangedEventArgs ve)
			{
				scroller.ViewChanged -= OnZoomScrolled;
				scroller.ChangeView(0, Math.Max(0, scroller.VerticalOffset - OffsetCorrection), null, true);
			}
			scroller.ViewChanged += OnZoomScrolled;
		}

		private void SetDetailsColumnsAsDefault_Click(object sender, RoutedEventArgs e)
		{
			LayoutPreferencesManager.SetDefaultLayoutPreferences(ColumnsViewModel);
		}

		[DynamicWindowsRuntimeCast(typeof(CheckBox))]
		private void ItemSelected_Checked(object sender, RoutedEventArgs e)
		{
			if (sender is CheckBox checkBox && checkBox.DataContext is ListedItem item && !FileList.SelectedItems.Contains(item))
				FileList.SelectedItems.Add(item);
		}

		[DynamicWindowsRuntimeCast(typeof(CheckBox))]
		private void ItemSelected_Unchecked(object sender, RoutedEventArgs e)
		{
			if (sender is not CheckBox checkBox)
				return;

			if (checkBox.DataContext is ListedItem item && FileList.SelectedItems.Contains(item))
				FileList.SelectedItems.Remove(item);

			// Workaround for #17298
			checkBox.IsTabStop = false;
			checkBox.IsEnabled = false;
			checkBox.IsEnabled = true;
			checkBox.IsTabStop = true;
			FileList.Focus(FocusState.Programmatic);
		}

		[DynamicWindowsRuntimeCast(typeof(CheckBox))]
		[DynamicWindowsRuntimeCast(typeof(ListViewItem))]
		private new void FileList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
		{
			if (!args.InRecycleQueue)
				args.ItemContainer.ContextFlyout ??= ItemContextMenuFlyout;

			var checkbox = FolderDisplaySettings.ShowCheckboxesWhenSelectingItems
				? GetSelectionCheckbox(args.ItemContainer)
				: null;

			if (checkbox is not null)
			{
				checkbox.Checked -= ItemSelected_Checked;
				checkbox.Unchecked -= ItemSelected_Unchecked;
			}

			base.FileList_ContainerContentChanging(sender, args);
			if (!args.InRecycleQueue && checkbox is not null)
				SynchronizeSelectionCheckbox(args.ItemContainer, checkbox, args.ItemContainer.IsSelected);
		}

		private readonly ConditionalWeakTable<SelectorItem, Tuple<object?, CheckBox>> selectionCheckboxCache = new();

		// The template-root identity check invalidates the cache when a container is re-templated
		[DynamicWindowsRuntimeCast(typeof(CheckBox))]
		private CheckBox? GetSelectionCheckbox(SelectorItem container)
		{
			var root = container.ContentTemplateRoot;
			if (selectionCheckboxCache.TryGetValue(container, out var cached) && ReferenceEquals(cached.Item1, root))
				return cached.Item2;

			if (container.FindDescendant("SelectionCheckbox") is not CheckBox checkbox)
				return null;

			selectionCheckboxCache.AddOrUpdate(container, new Tuple<object?, CheckBox>(root, checkbox));
			return checkbox;
		}

		[DynamicWindowsRuntimeCast(typeof(ListViewItem))]
		[DynamicWindowsRuntimeCast(typeof(CheckBox))]
		private void SetCheckboxSelectionState(object item, bool isSelected)
		{
			if (FileList.ContainerFromItem(item) is ListViewItem container &&
				GetSelectionCheckbox(container) is { } checkbox)
				SynchronizeSelectionCheckbox(container, checkbox, isSelected);
		}

		private void SynchronizeSelectionCheckbox(SelectorItem container, CheckBox checkbox, bool isSelected)
		{
			checkbox.Checked -= ItemSelected_Checked;
			checkbox.Unchecked -= ItemSelected_Unchecked;
			checkbox.IsChecked = isSelected;
			checkbox.Checked += ItemSelected_Checked;
			checkbox.Unchecked += ItemSelected_Unchecked;
			UpdateCheckboxVisibility(container, checkbox, checkbox.IsPointerOver);
		}

		[DynamicWindowsRuntimeCast(typeof(CheckBox))]
		[DynamicWindowsRuntimeCast(typeof(ListViewItem))]
		private void SelectionCheckbox_Loaded(object sender, RoutedEventArgs e)
		{
			if (FolderDisplaySettings.ShowCheckboxesWhenSelectingItems && sender is CheckBox checkbox &&
				checkbox.FindAscendant<ListViewItem>() is { } container)
			{
				selectionCheckboxCache.AddOrUpdate(container, new Tuple<object?, CheckBox>(container.ContentTemplateRoot, checkbox));
				SynchronizeSelectionCheckbox(container, checkbox, container.IsSelected);
			}
		}

		[DynamicWindowsRuntimeCast(typeof(TextBlock))]
		[DynamicWindowsRuntimeCast(typeof(StackPanel))]
		private void TagItem_Tapped(object sender, TappedRoutedEventArgs e)
		{
			var tagName = ((sender as StackPanel)?.Children[TAG_TEXT_BLOCK] as TextBlock)?.Text;
			if (tagName is null)
				return;

			ParentShellPageInstance?.SubmitSearch(FolderSearch.FormatTagQuery(tagName));
		}

		[DynamicWindowsRuntimeCast(typeof(UserControl))]
		private void FileTag_PointerEntered(object sender, PointerRoutedEventArgs e)
		{
			VisualStateManager.GoToState((UserControl)sender, "PointerOver", true);
		}

		[DynamicWindowsRuntimeCast(typeof(UserControl))]
		private void FileTag_PointerExited(object sender, PointerRoutedEventArgs e)
		{
			VisualStateManager.GoToState((UserControl)sender, "Normal", true);
		}

		[DynamicWindowsRuntimeCast(typeof(StackPanel))]
		[DynamicWindowsRuntimeCast(typeof(FontIcon))]
		[DynamicWindowsRuntimeCast(typeof(TextBlock))]
		private async void RemoveTagIcon_Tapped(object sender, TappedRoutedEventArgs e)
		{
			var parent = (sender as FontIcon)?.Parent as StackPanel;
			var tagName = (parent?.Children[TAG_TEXT_BLOCK] as TextBlock)?.Text;

			if (tagName is null || parent?.DataContext is not ListedItem item)
				return;

			var tagId = FileTagsSettingsService.GetTagsByName(tagName).FirstOrDefault()?.Uid;

			if (tagId is not null)
			{
				var fileTags = item.FileTags
					?? throw new InvalidOperationException("The selected item does not have initialized tags.");
				item.FileTags = fileTags
					.Except((string[])[tagId])
					.ToArray();

				if (ParentShellPageInstance is not null)
				{
					var shellViewModel = ParentShellPageInstance.GetRequiredShellViewModel();
					await shellViewModel.RefreshTagGroups();
				}
			}

			e.Handled = true;
		}

		private void SelectionCheckbox_PointerEntered(object sender, PointerRoutedEventArgs e) =>
			SelectionCheckbox_PointerChanged(sender, isPointerOver: true);

		private void SelectionCheckbox_PointerExited(object sender, PointerRoutedEventArgs e) =>
			SelectionCheckbox_PointerChanged(sender, isPointerOver: false);

		private void SelectionCheckbox_PointerCanceled(object sender, PointerRoutedEventArgs e) =>
			SelectionCheckbox_PointerChanged(sender, isPointerOver: false);

		[DynamicWindowsRuntimeCast(typeof(CheckBox))]
		[DynamicWindowsRuntimeCast(typeof(ListViewItem))]
		private void SelectionCheckbox_PointerChanged(object sender, bool isPointerOver)
		{
			if (FolderDisplaySettings.ShowCheckboxesWhenSelectingItems && sender is CheckBox checkbox &&
				checkbox.FindAscendant<ListViewItem>() is { } container)
				UpdateCheckboxVisibility(container, checkbox, isPointerOver);
		}

		[DynamicWindowsRuntimeCast(typeof(UserControl))]
		private static void UpdateCheckboxVisibility(SelectorItem container, CheckBox checkbox, bool isPointerOver)
		{
			bool showCheckbox = container.IsSelected || isPointerOver;
			checkbox.Opacity = showCheckbox ? 1 : 0;
			if (container.ContentTemplateRoot is UserControl root)
				VisualStateManager.GoToState(root, showCheckbox ? "ShowCheckbox" : "HideCheckbox", true);
		}

		private void FolderDisplaySettings_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName != nameof(FolderDisplaySettings.ShowCheckboxesWhenSelectingItems))
				return;

			if (!FolderDisplaySettings.ShowCheckboxesWhenSelectingItems)
				ResetCheckboxVisualStates();
			else
				UpdateSelectAllCheckboxState();
		}

		[DynamicWindowsRuntimeCast(typeof(UserControl))]
		private void ResetCheckboxVisualStates()
		{
			foreach (var entry in selectionCheckboxCache)
			{
				if (entry.Value.Item1 is UserControl root)
					VisualStateManager.GoToState(root, "HideCheckbox", false);
			}
			selectionCheckboxCache.Clear();
		}

		// Workaround for https://github.com/microsoft/microsoft-ui-xaml/issues/170
		private void TextBlock_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs e)
		{
			SetToolTip(sender);
		}

		[DynamicWindowsRuntimeCast(typeof(TextBlock))]
		private void TextBlock_DataContextChanged(FrameworkElement sender, DataContextChangedEventArgs e)
		{
			if (sender is TextBlock textBlock)
				SetToolTip(textBlock);
		}

		private void SetToolTip(TextBlock textBlock)
		{
			ToolTipService.SetToolTip(textBlock, textBlock.IsTextTrimmed ? textBlock.Text : null);
		}

		private async void ViewSizeButton_Click(object sender, RoutedEventArgs e)
		{
			if (sender is not FrameworkElement { DataContext: ListedItem item })
				return;

			item.IsCalculatingSize = true;
			var sizeProvider = Ioc.Default.GetRequiredService<Services.SizeProvider.ISizeProvider>();
			var updateTask = Task.Run(() => sizeProvider.UpdateAsync(item.ItemPath!, default));

			try
			{
				if (await Task.WhenAny(updateTask, Task.Delay(300)) != updateTask)
					item.ShowCalculatingText = true;
				await updateTask;
			}
			finally
			{
				item.ShowCalculatingText = false;
				item.IsCalculatingSize = false;
			}
		}

		private void FileList_LosingFocus(UIElement sender, LosingFocusEventArgs args)
		{
			// Fixes an issue where clicking an empty space would scroll to the top of the file list
			if (args.NewFocusedElement == FileList)
				args.TryCancel();
		}

		private void FileListHeader_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
		{
			// Fixes an issue where double clicking the column header would navigate back as if clicking on empty space
			e.Handled = true;
		}

		private static GitProperties GetEnabledGitProperties(ColumnsViewModel columnsViewModel)
		{
			var enableStatus = !columnsViewModel.GitStatusColumn.IsHidden && !columnsViewModel.GitStatusColumn.UserCollapsed;
			var enableCommit = !columnsViewModel.GitLastCommitDateColumn.IsHidden && !columnsViewModel.GitLastCommitDateColumn.UserCollapsed
				|| !columnsViewModel.GitLastCommitMessageColumn.IsHidden && !columnsViewModel.GitLastCommitMessageColumn.UserCollapsed
				|| !columnsViewModel.GitCommitAuthorColumn.IsHidden && !columnsViewModel.GitCommitAuthorColumn.UserCollapsed
				|| !columnsViewModel.GitLastCommitShaColumn.IsHidden && !columnsViewModel.GitLastCommitShaColumn.UserCollapsed;
			return (enableStatus, enableCommit) switch
			{
				(true, true) => GitProperties.All,
				(true, false) => GitProperties.Status,
				(false, true) => GitProperties.Commit,
				(false, false) => GitProperties.None
			};
		}
	}
}
