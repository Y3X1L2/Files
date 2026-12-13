// Copyright (c) Files Community
// Licensed under the MIT License.

using Files.App.Services.SizeProvider;
using Files.Shared.Helpers;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Search;
using Windows.Win32;
using Windows.Win32.System.SystemServices;
using static Files.App.Helpers.Win32PInvoke;
using ByteSize = ByteSizeLib.ByteSize;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using FileAttributes = System.IO.FileAttributes;

namespace Files.App.ViewModels
{
	/// <summary>
	/// Represents view model of <see cref="IShellPage"/>.
	/// </summary>
	public sealed partial class ShellViewModel : ObservableObject, IDisposable
	{
		private const int MaxSearchResultsAppendedPerTick = 500;

		private readonly SemaphoreSlim enumFolderSemaphore;
		private readonly SemaphoreSlim getFileOrFolderSemaphore;
		private readonly SemaphoreSlim bulkOperationSemaphore;
		private readonly SemaphoreSlim loadThumbnailSemaphore;
		private readonly SemaphoreSlim gitPropertiesSemaphore;
		private readonly ConcurrentDictionary<IGitItem, byte> pendingGitLoads = new();
		private readonly ConcurrentDictionary<string, CancellationTokenSource> thumbnailRetryDebounce;
		private readonly ConcurrentDictionary<string, (uint IconSize, bool CheckedCachedThumbnail)> initialThumbnailLoads;
		private readonly ConcurrentQueue<(uint Action, string FileName)> operationQueue;
		private readonly ConcurrentQueue<uint> gitChangesQueue;
		private readonly ConcurrentDictionary<string, bool> itemLoadQueue;
		private readonly AsyncManualResetEvent operationEvent;
		private readonly AsyncManualResetEvent gitChangedEvent;
		private readonly DispatcherQueue dispatcherQueue;
		private readonly string folderTypeTextLocalized = Strings.Folder.GetLocalizedResource();

		private Task? aProcessQueueAction;
		private Task? gitProcessQueueAction;

		// Files and folders list for manipulating
		private ConcurrentCollection<ListedItem> filesAndFolders;

		// Search results waiting to be displayed, only accessed on the UI thread
		private readonly Queue<ListedItem> pendingSearchResults = new();

		private readonly IWindowsIniService WindowsIniService = Ioc.Default.GetRequiredService<IWindowsIniService>();
		private readonly IWindowsJumpListService jumpListService = Ioc.Default.GetRequiredService<IWindowsJumpListService>();
		private readonly IDialogService dialogService = Ioc.Default.GetRequiredService<IDialogService>();
		private IUserSettingsService UserSettingsService { get; } = Ioc.Default.GetRequiredService<IUserSettingsService>();
		private readonly INetworkService NetworkService = Ioc.Default.GetRequiredService<INetworkService>();
		private readonly IFileTagsSettingsService fileTagsSettingsService = Ioc.Default.GetRequiredService<IFileTagsSettingsService>();
		private readonly IIconCacheService iconCacheService = Ioc.Default.GetRequiredService<IIconCacheService>();
		private readonly ISizeProvider folderSizeProvider = Ioc.Default.GetRequiredService<ISizeProvider>();
		private readonly IStorageCacheService fileListCache = Ioc.Default.GetRequiredService<IStorageCacheService>();
		private readonly IWindowsSecurityService WindowsSecurityService = Ioc.Default.GetRequiredService<IWindowsSecurityService>();
		private readonly IStorageTrashBinService StorageTrashBinService = Ioc.Default.GetRequiredService<IStorageTrashBinService>();
		private readonly IContentPageContext ContentPageContext = Ioc.Default.GetRequiredService<IContentPageContext>();

		// Only used for Binding and ApplyFilesAndFoldersChangesAsync, don't manipulate on this!
		public GroupableBulkConcurrentObservableCollection<ListedItem> FilesAndFolders { get; }

		// Number of folders in FilesAndFolders
		public int FoldersCount { get; private set; }

		private readonly LayoutPreferencesManager folderSettings;

		private ListedItem? currentFolder;
		public ListedItem? CurrentFolder
		{
			get => currentFolder;
			private set => SetProperty(ref currentFolder, value);
		}

		private string? _SolutionFilePath;
		public string? SolutionFilePath
		{
			get => _SolutionFilePath;
			private set => SetProperty(ref _SolutionFilePath, value);
		}

		private ImageSource? _FolderBackgroundImageSource;
		public ImageSource? FolderBackgroundImageSource
		{
			get => _FolderBackgroundImageSource;
			private set => SetProperty(ref _FolderBackgroundImageSource, value);
		}

		private float _FolderBackgroundImageOpacity = 1f;
		public float FolderBackgroundImageOpacity
		{
			get => _FolderBackgroundImageOpacity;
			private set => SetProperty(ref _FolderBackgroundImageOpacity, value);
		}

		private Stretch _FolderBackgroundImageFit = Stretch.UniformToFill;
		public Stretch FolderBackgroundImageFit
		{
			get => _FolderBackgroundImageFit;
			private set => SetProperty(ref _FolderBackgroundImageFit, value);
		}

		private VerticalAlignment _FolderBackgroundImageVerticalAlignment = VerticalAlignment.Center;
		public VerticalAlignment FolderBackgroundImageVerticalAlignment
		{
			get => _FolderBackgroundImageVerticalAlignment;
			private set => SetProperty(ref _FolderBackgroundImageVerticalAlignment, value);
		}

		private HorizontalAlignment _FolderBackgroundImageHorizontalAlignment = HorizontalAlignment.Center;
		public HorizontalAlignment FolderBackgroundImageHorizontalAlignment
		{
			get => _FolderBackgroundImageHorizontalAlignment;
			private set => SetProperty(ref _FolderBackgroundImageHorizontalAlignment, value);
		}

		private ImageSource? _FolderThumbnailImageSource;
		public ImageSource? FolderThumbnailImageSource
		{
			get => _FolderThumbnailImageSource;
			private set => SetProperty(ref _FolderThumbnailImageSource, value);
		}

		private BitmapImage? _SearchIconBitmapImage;
		public BitmapImage? SearchIconBitmapImage
		{
			get => _SearchIconBitmapImage;
			private set => SetProperty(ref _SearchIconBitmapImage, value);
		}


		public bool ShowFilterHeader =>
			UserSettingsService.GeneralSettingsService.ShowFilterHeader &&
			WorkingDirectory != "Home" &&
			WorkingDirectory != "ReleaseNotes" &&
			WorkingDirectory != "Settings";

		private GitProperties _EnabledGitProperties;
		public GitProperties EnabledGitProperties
		{
			get => _EnabledGitProperties;
			set
			{
				if (SetProperty(ref _EnabledGitProperties, value) && value is not GitProperties.None)
				{
					foreach (var item in filesAndFolders)
					{
						if (item is IGitItem gitItem &&
							(!gitItem.StatusPropertiesInitialized && value is (GitProperties.All or GitProperties.Status)
							|| !gitItem.CommitPropertiesInitialized && value is (GitProperties.All or GitProperties.Commit)))
						{
							_ = LoadGitPropertiesAsync(gitItem);
						}
					}
				}
			}
		}

		public CollectionViewSource? viewSource;

		private FileSystemWatcher? watcher;

		private static BitmapImage? shieldIcon;

		private CancellationTokenSource addFilesCTS;
		private CancellationTokenSource semaphoreCTS;
		private CancellationTokenSource loadPropsCTS;
		private CancellationTokenSource watcherCTS;
		private CancellationTokenSource? searchCTS;
		private CancellationTokenSource? updateTagGroupCTS;
		private CancellationTokenSource? filterDebounceCS;
		private CancellationTokenSource? networkAvailabilityCTS;
		private bool isDisposed;

		public event EventHandler? FocusFilterHeader;

		public event EventHandler? DirectoryInfoUpdated;

		public event EventHandler? GitDirectoryUpdated;

		public event EventHandler<List<ListedItem>>? OnSelectionRequestedEvent;

		public string? WorkingDirectory { get; private set; }

		public string? GitDirectory { get; private set; }

		public bool IsValidGitDirectory { get; private set; }

		public List<IniSectionDataItem>? DesktopIni { get; private set; }

		private StorageFolderWithPath? currentStorageFolder;
		private readonly object workingRootLock = new();
		private StorageFolderWithPath? workingRoot;
		private string? workingRootPath;
		private string? workingRootSourcePath;
		private bool isWorkingRootResolved = true;
		private Task<StorageFolderWithPath?>? workingRootTask;

		private const int MaxCachedDirectories = 8;
		private const int MaxCachedItemsPerDirectory = 4000;
		private const int MaxTotalCachedItems = 12000;

		private readonly object directoryCacheLock = new();
		private readonly Dictionary<string, LinkedListNode<DirectorySnapshot>> directorySnapshotMap = new(StringComparer.OrdinalIgnoreCase);
		private readonly LinkedList<DirectorySnapshot> directorySnapshotLru = new();
		private int totalCachedSnapshotItems;
		private string? loadedDirectoryPath;
		private volatile bool currentDirectorySnapshotDirty;
		private bool currentDirectorySnapshotSaved;

		private sealed class DirectorySnapshot
		{
			public required string DirectoryKey { get; init; }
			public required string DirectoryPath { get; init; }
			public required ListedItem[] Items { get; init; }
			public required ListedItem CurrentFolder { get; init; }
			public required SortOption SortOption { get; init; }
			public required SortDirection SortDirection { get; init; }
			public required GroupOption GroupOption { get; init; }
			public required SortDirection GroupDirection { get; init; }
			public required GroupByDateUnit GroupByDateUnit { get; init; }
			public required bool ShowHiddenItems { get; init; }
			public required bool ShowProtectedSystemFiles { get; init; }
			public required bool ShowDotFiles { get; init; }
			public required bool ShowFileExtensions { get; init; }
			public required bool AreAlternateStreamsVisible { get; init; }
			public required bool SortDirectoriesAlongsideFiles { get; init; }
			public required bool SortFilesFirst { get; init; }
			public required bool IsGitRepository { get; init; }
			public required string? GitDirectory { get; init; }
			public required bool IsValidGitDirectory { get; init; }
			public required int FilesCount { get; init; }
			public required int FoldersCount { get; init; }
			public required uint IconSize { get; init; }
			public required bool MayHaveCloudSync { get; init; }
			public required CloudDriveSyncStatus? CloudSyncStatus { get; init; }
			public required HashSet<string>? SpecialAttributePaths { get; init; }
			public required List<IniSectionDataItem>? DesktopIni { get; init; }
			public required string? SolutionFilePath { get; init; }
		}

		// Carries the enumeration's cloud sync result to the post-enum switch, avoiding a second query.
		private CloudDriveSyncStatus? enumeratedCloudSyncStatus;

		// Per-directory classification populated during enumeration to avoid redundant WinRT/Registry/DriveInfo calls per item.
		private ConcurrentDictionary<string, byte>? win32SpecialAttributePaths;
		private bool isCurrentDirectoryWin32Enumerated;
		private bool currentDirectoryMayHaveCloudSync;
		private string? currentDirectoryNetworkRoot;
		private bool? currentDirectoryIsNetwork;
		private Lazy<ConcurrentDictionary<string, ulong?>>? directoryKnownTaggedPaths;
		private GitStatusSnapshot? gitStatusSnapshot;

		private sealed class GitStatusSnapshot
		{
			public required string WorkingDirectory { get; init; }
			public required string RepositoryPath { get; init; }
			public required string RepositoryRoot { get; init; }
			public required Dictionary<string, ChangeKind> StatusByRelativePath { get; init; }
			public required HashSet<string> SubmoduleRelativePaths { get; init; }
			public ChangeKind RootStatus { get; init; }
		}

		public delegate void WorkingDirectoryModifiedEventHandler(object? sender, WorkingDirectoryModifiedEventArgs e);

		public event WorkingDirectoryModifiedEventHandler? WorkingDirectoryModified;

		public delegate void PageTypeUpdatedEventHandler(object? sender, PageTypeUpdatedEventArgs e);

		public event PageTypeUpdatedEventHandler? PageTypeUpdated;

		public delegate void ItemLoadStatusChangedEventHandler(object? sender, ItemLoadStatusChangedEventArgs e);

		public event ItemLoadStatusChangedEventHandler? ItemLoadStatusChanged;

		public void InvokeFocusFilterHeader()
		{
			FocusFilterHeader?.Invoke(this, EventArgs.Empty);
		}

		private int workingDirectoryRevision;
		private Task<(string? Directory, bool HasHead)>? workingDirectoryGitProbe;

		public async Task SetWorkingDirectoryAsync(string? value, bool overlapDirectoryLoad = false)
		{
			if (string.IsNullOrWhiteSpace(value))
				return;

			var revision = ++workingDirectoryRevision;
			if (value != WorkingDirectory)
			{
				TrySaveCurrentDirectorySnapshot(nextPath: value);
				FilesAndFoldersFilter = null;
				InvalidateGitStatusSnapshot();
			}

			var pathRoot = FtpHelpers.IsFtpPath(value) ? null : Path.GetPathRoot(value);
			var gitProbe = Task.Run(async () =>
			{
				var directory = GitHelpers.GetGitRepositoryPath(value, pathRoot);
				var head = await GitHelpers.GetRepositoryHeadName(directory);
				return (Directory: directory, HasHead: !string.IsNullOrEmpty(head));
			});

			var isLibrary = false;
			string? name = null;
			if (App.LibraryManager.TryGetLibrary(value, out var library))
			{
				isLibrary = true;
				name = library.Text;
			}

			WorkingDirectoryModified?.Invoke(this, new WorkingDirectoryModifiedEventArgs { Path = value, IsLibrary = isLibrary, Name = name });
			_ = ShellFolderColumns.GetAsync(value);

			if (isLibrary || FtpHelpers.IsFtpPath(value) || !Path.IsPathRooted(value))
			{
				currentStorageFolder = null;
				ResetWorkingRootState(rootPath: null, sourcePath: null, resolved: true);
			}
			else
			{
				lock (workingRootLock)
				{
					if (!string.Equals(workingRootPath, pathRoot, StringComparison.OrdinalIgnoreCase))
					{
						workingRootPath = pathRoot;
						workingRootSourcePath = value;
						workingRoot = null;
						workingRootTask = null;
						isWorkingRootResolved = false;
					}
				}
			}

			if (value == "Home" || value == "ReleaseNotes" || value == "Settings")
				currentStorageFolder = null;
			else
				_ = Task.Run(() => jumpListService.AddFolderAsync(value));

			WorkingDirectory = value;
			workingDirectoryGitProbe = gitProbe;
			if (!overlapDirectoryLoad)
			{
				var state = await gitProbe;
				if (isDisposed || revision != workingDirectoryRevision)
					return;

				GitDirectory = state.Directory;
				IsValidGitDirectory = state.HasHead;
			}

			_ = UpdateFolderThumbnailImageSource();

			OnPropertyChanged(nameof(WorkingDirectory));
			OnPropertyChanged(nameof(ShowFilterHeader));
		}

		private void ResetWorkingRootState(string? rootPath, string? sourcePath, bool resolved)
		{
			lock (workingRootLock)
			{
				workingRootPath = rootPath;
				workingRootSourcePath = sourcePath;
				workingRoot = null;
				workingRootTask = null;
				isWorkingRootResolved = resolved;
			}
		}

		private Task<StorageFolderWithPath?> EnsureWorkingRootAsync(CancellationToken cancellationToken = default)
		{
			Task<StorageFolderWithPath?> resolveTask;
			lock (workingRootLock)
			{
				if (isWorkingRootResolved)
					return Task.FromResult(workingRoot);

				var expectedRootPath = workingRootPath;
				var sourcePath = workingRootSourcePath;
				if (string.IsNullOrEmpty(expectedRootPath) || string.IsNullOrEmpty(sourcePath))
				{
					isWorkingRootResolved = true;
					workingRoot = null;
					workingRootTask = null;
					return Task.FromResult<StorageFolderWithPath?>(null);
				}

				resolveTask = workingRootTask ??= ResolveWorkingRootCoreAsync(expectedRootPath, sourcePath);
			}

			return cancellationToken.CanBeCanceled
				? resolveTask.WaitAsync(cancellationToken)
				: resolveTask;
		}

		private async Task<StorageFolderWithPath?> ResolveWorkingRootCoreAsync(string expectedRootPath, string sourcePath)
		{
			var root = await FilesystemTasks.WrapNullable(() => DriveHelpers.GetRootFromPathAsync(sourcePath)).ConfigureAwait(false);
			lock (workingRootLock)
			{
				if (!isDisposed && string.Equals(workingRootPath, expectedRootPath, StringComparison.OrdinalIgnoreCase))
				{
					workingRoot = root;
					isWorkingRootResolved = true;
					workingRootTask = null;
					return root;
				}

				return workingRoot;
			}
		}

		public async Task<FilesystemResult<BaseStorageFolder>> GetFolderFromPathAsync(string value, CancellationToken cancellationToken = default)
		{
			await getFileOrFolderSemaphore.WaitAsync(cancellationToken);
			try
			{
				var root = await EnsureWorkingRootAsync(cancellationToken);
				return await FilesystemTasks.WrapNullable(() => StorageFileExtensions.DangerousGetFolderFromPathAsync(value, root, currentStorageFolder));
			}
			finally
			{
				getFileOrFolderSemaphore.Release();
			}
		}

		public async Task<FilesystemResult<BaseStorageFile>> GetFileFromPathAsync(string value, CancellationToken cancellationToken = default)
		{
			await getFileOrFolderSemaphore.WaitAsync(cancellationToken);
			try
			{
				var root = await EnsureWorkingRootAsync(cancellationToken);
				return await FilesystemTasks.WrapNullable(() => StorageFileExtensions.DangerousGetFileFromPathAsync(value, root, currentStorageFolder));
			}
			finally
			{
				getFileOrFolderSemaphore.Release();
			}
		}

		public async Task<FilesystemResult<StorageFolderWithPath>> GetFolderWithPathFromPathAsync(string value, CancellationToken cancellationToken = default)
		{
			await getFileOrFolderSemaphore.WaitAsync(cancellationToken);
			try
			{
				var root = await EnsureWorkingRootAsync(cancellationToken);
				return await FilesystemTasks.Wrap(() => StorageFileExtensions.DangerousGetFolderWithPathFromPathAsync(value, root, currentStorageFolder));
			}
			finally
			{
				getFileOrFolderSemaphore.Release();
			}
		}

		public async Task<FilesystemResult<StorageFileWithPath>> GetFileWithPathFromPathAsync(string value, CancellationToken cancellationToken = default)
		{
			await getFileOrFolderSemaphore.WaitAsync(cancellationToken);
			try
			{
				var root = await EnsureWorkingRootAsync(cancellationToken);
				return await FilesystemTasks.Wrap(() => StorageFileExtensions.DangerousGetFileWithPathFromPathAsync(value, root, currentStorageFolder));
			}
			finally
			{
				getFileOrFolderSemaphore.Release();
			}
		}

		private EmptyTextType emptyTextType;
		public EmptyTextType EmptyTextType
		{
			get => emptyTextType;
			set => SetProperty(ref emptyTextType, value);
		}

		private bool isNetworkDiscoveryInfoBarOpen;
		public bool IsNetworkDiscoveryInfoBarOpen
		{
			get => isNetworkDiscoveryInfoBarOpen;
			set => SetProperty(ref isNetworkDiscoveryInfoBarOpen, value);
		}

		private bool isLocationUnavailable;
		public bool IsLocationUnavailable
		{
			get => isLocationUnavailable;
			set
			{
				if (SetProperty(ref isLocationUnavailable, value))
					UpdateEmptyTextType();
			}
		}

		private string? locationUnavailableGlyph;
		public string? LocationUnavailableGlyph
		{
			get => locationUnavailableGlyph;
			set => SetProperty(ref locationUnavailableGlyph, value);
		}

		private string? locationUnavailableTitle;
		public string? LocationUnavailableTitle
		{
			get => locationUnavailableTitle;
			set => SetProperty(ref locationUnavailableTitle, value);
		}

		private string? locationUnavailableMessage;
		public string? LocationUnavailableMessage
		{
			get => locationUnavailableMessage;
			set => SetProperty(ref locationUnavailableMessage, value);
		}

		private enum LocationUnavailableKind
		{
			AccessDenied,
			NotFound,
			DriveUnplugged,
			PasswordRequired,
		}

		private void ShowLocationUnavailable(LocationUnavailableKind kind, string? message = null)
		{
			(LocationUnavailableGlyph, LocationUnavailableTitle, LocationUnavailableMessage) = kind switch
			{
				LocationUnavailableKind.AccessDenied => ("\uE72E", Strings.AccessDenied.GetLocalizedResource(), Strings.AccessDeniedToFolder.GetLocalizedResource()),
				LocationUnavailableKind.NotFound => ("\uE838", Strings.FolderNotFoundDialogTitle.GetLocalizedResource(), Strings.FolderNotFoundDialogText.GetLocalizedResource()),
				LocationUnavailableKind.PasswordRequired => ("\uE8D7", Strings.PasswordRequired.GetLocalizedResource(), Strings.PasswordRequiredMessage.GetLocalizedResource()),
				_ => ("\uE7BA", Strings.DriveUnpluggedDialogTitle.GetLocalizedResource(), message ?? Strings.DriveUnpluggedDialogText.GetLocalizedResource()),
			};

			// The previous listing stays visible through navigation, so drop it before showing the indicator
			FilesAndFolders.Clear();
			FoldersCount = 0;
			IsLocationUnavailable = true;
		}

		private void ShowLocationInaccessibleOrMissing(string path)
		{
			// A folder pending deletion fails enumeration with ERROR_ACCESS_DENIED;
			// Directory.Exists is false for it but true for folders that deny listing
			if (Directory.Exists(path))
			{
				ShowLocationUnavailable(LocationUnavailableKind.AccessDenied);
			}
			else
			{
				ShowLocationUnavailable(LocationUnavailableKind.NotFound);
				WatchForLocationRestoration(path);
			}
		}

		private FileSystemWatcher? locationRestorationWatcher;

		private void WatchForLocationRestoration(string path)
		{
			StopWatchingForLocationRestoration();

			var trimmedPath = path.TrimEnd(Path.DirectorySeparatorChar);
			var parentPath = Path.GetDirectoryName(trimmedPath);
			var folderName = Path.GetFileName(trimmedPath);
			if (string.IsNullOrEmpty(parentPath) || string.IsNullOrEmpty(folderName) || !Directory.Exists(parentPath))
				return;

			try
			{
				var restorationWatcher = new FileSystemWatcher(parentPath, folderName)
				{
					NotifyFilter = NotifyFilters.DirectoryName
				};
				restorationWatcher.Created += LocationRestorationWatcher_Restored;
				restorationWatcher.Renamed += LocationRestorationWatcher_Restored;
				locationRestorationWatcher = restorationWatcher;
				restorationWatcher.EnableRaisingEvents = true;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// Parent folder was removed or is inaccessible
				StopWatchingForLocationRestoration();
				return;
			}

			// The folder may have been restored before the watcher was armed
			if (Directory.Exists(path))
				LocationRestorationWatcher_Restored(this, new FileSystemEventArgs(WatcherChangeTypes.Created, parentPath, folderName));
		}

		private void StopWatchingForLocationRestoration()
		{
			if (Interlocked.Exchange(ref locationRestorationWatcher, null) is FileSystemWatcher restorationWatcher)
				restorationWatcher.Dispose();
		}

		private async void LocationRestorationWatcher_Restored(object sender, FileSystemEventArgs e)
		{
			if (Interlocked.Exchange(ref locationRestorationWatcher, null) is not FileSystemWatcher restorationWatcher)
				return;

			restorationWatcher.Dispose();
			await dispatcherQueue.EnqueueOrInvokeAsync(() => RefreshItems(null));
		}

		private NetworkAvailability networkAvailability = NetworkAvailability.All;
		public NetworkAvailability NetworkAvailability
		{
			get => networkAvailability;
			private set
			{
				if (SetProperty(ref networkAvailability, value))
					OnPropertyChanged(nameof(NetworkDiscoveryInfoBarMessage));
			}
		}

		public string NetworkDiscoveryInfoBarMessage
		{
			get
			{
				return NetworkAvailability switch
				{
					NetworkAvailability.None => Strings.NetworkDiscoveryAndFileSharingTurnedOffInfoBarMessage.GetLocalizedResource(),
					NetworkAvailability.Discovery => Strings.FileSharingTurnedOffInfoBarMessage.GetLocalizedResource(),
					NetworkAvailability.Sharing => Strings.NetworkDiscoveryTurnedOffInfoBarMessage.GetLocalizedResource(),
					_ => string.Empty,
				};
			}
		}

		public async Task UpdateFolderThumbnailImageSource()
		{
			FolderThumbnailImageSource = await NavigationHelpers.GetIconForPathAsync(WorkingDirectory);
		}

		public async Task UpdateSortOptionStatusAsync()
		{
			OnPropertyChanged(nameof(IsSortedByName));
			OnPropertyChanged(nameof(IsSortedByDate));
			OnPropertyChanged(nameof(IsSortedByType));
			OnPropertyChanged(nameof(IsSortedBySize));
			OnPropertyChanged(nameof(IsSortedByPath));
			OnPropertyChanged(nameof(IsSortedByOriginalPath));
			OnPropertyChanged(nameof(IsSortedByDateDeleted));
			OnPropertyChanged(nameof(IsSortedByDateCreated));
			OnPropertyChanged(nameof(IsSortedBySyncStatus));
			OnPropertyChanged(nameof(IsSortedByFileTag));

			currentDirectorySnapshotSaved = false;
			await OrderFilesAndFoldersAsync();
			await ApplyFilesAndFoldersChangesAsync();
		}

		public async Task UpdateSortDirectionStatusAsync()
		{
			OnPropertyChanged(nameof(IsSortedAscending));
			OnPropertyChanged(nameof(IsSortedDescending));

			currentDirectorySnapshotSaved = false;
			await OrderFilesAndFoldersAsync();
			await ApplyFilesAndFoldersChangesAsync();
		}

		public async Task UpdateSortDirectoriesAlongsideFilesAsync()
		{
			OnPropertyChanged(nameof(AreDirectoriesSortedAlongsideFiles));

			currentDirectorySnapshotSaved = false;
			await OrderFilesAndFoldersAsync();
			await ApplyFilesAndFoldersChangesAsync();
		}

		public async Task UpdateSortFilesFirstAsync()
		{
			OnPropertyChanged(nameof(AreFilesSortedFirst));

			currentDirectorySnapshotSaved = false;
			await OrderFilesAndFoldersAsync();
			await ApplyFilesAndFoldersChangesAsync();
		}

		private void UpdateSortAndGroupOptions()
		{
			OnPropertyChanged(nameof(IsSortedByName));
			OnPropertyChanged(nameof(IsSortedByDate));
			OnPropertyChanged(nameof(IsSortedByType));
			OnPropertyChanged(nameof(IsSortedBySize));
			OnPropertyChanged(nameof(IsSortedByPath));
			OnPropertyChanged(nameof(IsSortedByOriginalPath));
			OnPropertyChanged(nameof(IsSortedByDateDeleted));
			OnPropertyChanged(nameof(IsSortedByDateCreated));
			OnPropertyChanged(nameof(IsSortedBySyncStatus));
			OnPropertyChanged(nameof(IsSortedByFileTag));
			OnPropertyChanged(nameof(IsSortedAscending));
			OnPropertyChanged(nameof(IsSortedDescending));
			OnPropertyChanged(nameof(AreDirectoriesSortedAlongsideFiles));
			OnPropertyChanged(nameof(AreFilesSortedFirst));
		}

		public bool IsSortedByName
		{
			get => folderSettings.DirectorySortOption == SortOption.Name;
			set
			{
				if (value)
				{
					folderSettings.DirectorySortOption = SortOption.Name;
					OnPropertyChanged(nameof(IsSortedByName));
				}
			}
		}

		public bool IsSortedByPath
		{
			get => folderSettings.DirectorySortOption == SortOption.Path;
			set
			{
				if (value)
				{
					folderSettings.DirectorySortOption = SortOption.Path;

					OnPropertyChanged(nameof(IsSortedByPath));
				}
			}
		}

		public bool IsSortedByOriginalPath
		{
			get => folderSettings.DirectorySortOption == SortOption.OriginalFolder;
			set
			{
				if (value)
				{
					folderSettings.DirectorySortOption = SortOption.OriginalFolder;

					OnPropertyChanged(nameof(IsSortedByOriginalPath));
				}
			}
		}

		public bool IsSortedByDateDeleted
		{
			get => folderSettings.DirectorySortOption == SortOption.DateDeleted;
			set
			{
				if (value)
				{
					folderSettings.DirectorySortOption = SortOption.DateDeleted;

					OnPropertyChanged(nameof(IsSortedByDateDeleted));
				}
			}
		}

		public bool IsSortedByDate
		{
			get => folderSettings.DirectorySortOption == SortOption.DateModified;
			set
			{
				if (value)
				{
					folderSettings.DirectorySortOption = SortOption.DateModified;

					OnPropertyChanged(nameof(IsSortedByDate));
				}
			}
		}

		public bool IsSortedByDateCreated
		{
			get => folderSettings.DirectorySortOption == SortOption.DateCreated;
			set
			{
				if (value)
				{
					folderSettings.DirectorySortOption = SortOption.DateCreated;

					OnPropertyChanged(nameof(IsSortedByDateCreated));
				}
			}
		}

		public bool IsSortedByType
		{
			get => folderSettings.DirectorySortOption == SortOption.FileType;
			set
			{
				if (value)
				{
					folderSettings.DirectorySortOption = SortOption.FileType;

					OnPropertyChanged(nameof(IsSortedByType));
				}
			}
		}

		public bool IsSortedBySize
		{
			get => folderSettings.DirectorySortOption == SortOption.Size;
			set
			{
				if (value)
				{
					folderSettings.DirectorySortOption = SortOption.Size;
					OnPropertyChanged(nameof(IsSortedBySize));
				}
			}
		}

		public bool IsSortedBySyncStatus
		{
			get => folderSettings.DirectorySortOption == SortOption.SyncStatus;
			set
			{
				if (value)
				{
					folderSettings.DirectorySortOption = SortOption.SyncStatus;
					OnPropertyChanged(nameof(IsSortedBySyncStatus));
				}
			}
		}

		public bool IsSortedByFileTag
		{
			get => folderSettings.DirectorySortOption == SortOption.FileTag;
			set
			{
				if (value)
				{
					folderSettings.DirectorySortOption = SortOption.FileTag;
					OnPropertyChanged(nameof(IsSortedByFileTag));
				}
			}
		}

		public bool IsSortedAscending
		{
			get => folderSettings.DirectorySortDirection == SortDirection.Ascending;
			set
			{
				folderSettings.DirectorySortDirection = value ? SortDirection.Ascending : SortDirection.Descending;
				OnPropertyChanged(nameof(IsSortedAscending));
				OnPropertyChanged(nameof(IsSortedDescending));
			}
		}

		public bool IsSortedDescending
		{
			get => !IsSortedAscending;
			set
			{
				folderSettings.DirectorySortDirection = value ? SortDirection.Descending : SortDirection.Ascending;
				OnPropertyChanged(nameof(IsSortedAscending));
				OnPropertyChanged(nameof(IsSortedDescending));
			}
		}

		public bool AreDirectoriesSortedAlongsideFiles
		{
			get => folderSettings.SortDirectoriesAlongsideFiles;
			set
			{
				folderSettings.SortDirectoriesAlongsideFiles = value;
				OnPropertyChanged(nameof(AreDirectoriesSortedAlongsideFiles));
			}
		}

		public bool AreFilesSortedFirst
		{
			get => folderSettings.SortFilesFirst;
			set
			{
				folderSettings.SortFilesFirst = value;
				OnPropertyChanged(nameof(AreFilesSortedFirst));
			}
		}

		public bool HasNoWatcher { get; private set; }

		public ShellViewModel(LayoutPreferencesManager folderSettingsViewModel)
		{
			folderSettings = folderSettingsViewModel;
			filesAndFolders = [];
			FilesAndFolders = [];
			operationQueue = new ConcurrentQueue<(uint Action, string FileName)>();
			gitChangesQueue = new ConcurrentQueue<uint>();
			itemLoadQueue = new ConcurrentDictionary<string, bool>();
			thumbnailRetryDebounce = new ConcurrentDictionary<string, CancellationTokenSource>();
			initialThumbnailLoads = new ConcurrentDictionary<string, (uint IconSize, bool CheckedCachedThumbnail)>(StringComparer.OrdinalIgnoreCase);
			addFilesCTS = new CancellationTokenSource();
			semaphoreCTS = new CancellationTokenSource();
			loadPropsCTS = new CancellationTokenSource();
			watcherCTS = new CancellationTokenSource();
			operationEvent = new AsyncManualResetEvent();
			gitChangedEvent = new AsyncManualResetEvent();
			enumFolderSemaphore = new SemaphoreSlim(1, 1);
			getFileOrFolderSemaphore = new SemaphoreSlim(50);
			bulkOperationSemaphore = new SemaphoreSlim(1, 1);
			loadThumbnailSemaphore = new SemaphoreSlim(8, 8);
			gitPropertiesSemaphore = new SemaphoreSlim(1, 1);
			dispatcherQueue = DispatcherQueue.GetForCurrentThread();

			UserSettingsService.OnSettingChangedEvent += UserSettingsService_OnSettingChangedEvent;
			fileTagsSettingsService.OnSettingImportedEvent += FileTagsSettingsService_OnSettingUpdated;
			fileTagsSettingsService.OnTagsUpdated += FileTagsSettingsService_OnSettingUpdated;
			folderSizeProvider.SizeChanged += FolderSizeProvider_SizeChanged;
			folderSettings.LayoutModeChangeRequested += LayoutModeChangeRequested;
			StorageTrashBinService.Watcher.ItemAdded += RecycleBinItemCreatedAsync;
			StorageTrashBinService.Watcher.ItemDeleted += RecycleBinItemDeletedAsync;
			StorageTrashBinService.Watcher.RefreshRequested += RecycleBinRefreshRequestedAsync;
		}

		private async void LayoutModeChangeRequested(object? sender, LayoutModeEventArgs e)
		{
			await dispatcherQueue.EnqueueOrInvokeAsync(CheckForBackgroundImage, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);

			if (e.LayoutMode == FolderLayoutModes.CardsView)
				_ = LoadContextualPropertiesForCardsViewAsync(loadPropsCTS.Token);
		}

		private async void RecycleBinRefreshRequestedAsync(object? sender, FileSystemEventArgs e)
		{
			if (!Constants.UserEnvironmentPaths.RecycleBinPath.Equals(CurrentFolder?.ItemPath, StringComparison.OrdinalIgnoreCase))
				return;

			await dispatcherQueue.EnqueueOrInvokeAsync(() =>
			{
				RefreshItems(null);
			});
		}

		private async void RecycleBinItemDeletedAsync(object? sender, FileSystemEventArgs e)
		{
			if (!Constants.UserEnvironmentPaths.RecycleBinPath.Equals(CurrentFolder?.ItemPath, StringComparison.OrdinalIgnoreCase))
				return;

			var removedItem = await RemoveFileOrFolderAsync(e.FullPath);

			if (removedItem is not null)
				await ApplyFilesAndFoldersChangesAsync();
		}

		private async void RecycleBinItemCreatedAsync(object? sender, FileSystemEventArgs e)
		{
			if (!Constants.UserEnvironmentPaths.RecycleBinPath.Equals(CurrentFolder?.ItemPath, StringComparison.OrdinalIgnoreCase))
				return;

			using var folderItem = SafetyExtensions.IgnoreExceptions(() => new ShellItem(ShellPath.GetRecycleBinParsingName(e.FullPath)));
			if (folderItem is null)
				return;

			var shellFileItem = ShellFolderExtensions.GetShellFileItem(folderItem);
			if (shellFileItem is null)
				throw new InvalidDataException("The recycle-bin item could not be converted to a shell item.");

			var newListedItem = await AddFileOrFolderFromShellFile(shellFileItem);
			if (newListedItem is null)
				return;

			await AddFileOrFolderAsync(newListedItem);
			await OrderFilesAndFoldersAsync();
			await ApplyFilesAndFoldersChangesAsync();
		}

		public async Task CalculateFolderSizeAsync(ListedItem item, CancellationToken cancellationToken = default)
		{
			item.IsCalculatingSize = true;
			var updateTask = Task.Run(() => folderSizeProvider.UpdateAsync(item.ItemPath!, cancellationToken));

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

		private async void FolderSizeProvider_SizeChanged(object? sender, Services.SizeProvider.SizeChangedEventArgs e)
		{
			try
			{
				await enumFolderSemaphore.WaitAsync(semaphoreCTS.Token);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			try
			{
				var matchingItem = filesAndFolders.ToList().FirstOrDefault(x => x.ItemPath == e.Path);
				if (matchingItem is not null && (e.ValueState is not SizeChangedValueState.Intermediate || (long)e.NewSize > matchingItem.FileSizeBytes))
				{
					await dispatcherQueue.EnqueueOrInvokeAsync(() =>
					{
						if (e.ValueState is SizeChangedValueState.None)
						{
							matchingItem.FileSizeBytes = 0;
							matchingItem.IsCalculatingSize = true;
							matchingItem.ShowCalculatingText = true;
						}
						else if (e.ValueState is SizeChangedValueState.Final || (long)e.NewSize > matchingItem.FileSizeBytes)
						{
							matchingItem.FileSizeBytes = (long)e.NewSize;
							matchingItem.FileSize = e.NewSize.ToSizeString();
							if (e.ValueState is SizeChangedValueState.Final)
							{
								matchingItem.ShowCalculatingText = false;
								matchingItem.IsCalculatingSize = false;
							}
						}

						DirectoryInfoUpdated?.Invoke(this, EventArgs.Empty);
					},
					Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
				}
			}
			finally
			{
				enumFolderSemaphore.Release();
			}
		}

		private async void FileTagsSettingsService_OnSettingUpdated(object? sender, EventArgs e)
		{
			ClearDirectorySnapshotCache();
			await dispatcherQueue.EnqueueOrInvokeAsync(() =>
			{
				if (WorkingDirectory != "Home" && WorkingDirectory != "ReleaseNotes" && WorkingDirectory != "Settings")
					RefreshItems(null);
			});
		}

		private async void UserSettingsService_OnSettingChangedEvent(object? sender, SettingChangedEventArgs e)
		{
			switch (e.SettingName)
			{
				case nameof(UserSettingsService.FoldersSettingsService.ShowFileExtensions):
				case nameof(UserSettingsService.FoldersSettingsService.ShowThumbnails):
				case nameof(UserSettingsService.FoldersSettingsService.ShowHiddenItems):
				case nameof(UserSettingsService.FoldersSettingsService.ShowProtectedSystemFiles):
				case nameof(UserSettingsService.FoldersSettingsService.AreAlternateStreamsVisible):
				case nameof(UserSettingsService.FoldersSettingsService.ShowDotFiles):
				case nameof(UserSettingsService.FoldersSettingsService.CalculateFolderSizes):
				case nameof(UserSettingsService.FoldersSettingsService.SelectFilesOnHover):
				case nameof(UserSettingsService.FoldersSettingsService.SizeUnitFormat):
					ClearDirectorySnapshotCache();
					await dispatcherQueue.EnqueueOrInvokeAsync(() =>
					{
						if (WorkingDirectory != "Home" && WorkingDirectory != "ReleaseNotes" && WorkingDirectory != "Settings")
							RefreshItems(null);
					});
					break;
				case nameof(UserSettingsService.LayoutSettingsService.DefaultSortOption):
				case nameof(UserSettingsService.LayoutSettingsService.DefaultGroupOption):
				case nameof(UserSettingsService.LayoutSettingsService.DefaultSortDirectoriesAlongsideFiles):
				case nameof(UserSettingsService.LayoutSettingsService.DefaultSortFilesFirst):
				case nameof(UserSettingsService.LayoutSettingsService.SyncFolderPreferencesAcrossDirectories):
				case nameof(UserSettingsService.LayoutSettingsService.DefaultGroupByDateUnit):
				case nameof(UserSettingsService.LayoutSettingsService.DefaultLayoutMode):
					await dispatcherQueue.EnqueueOrInvokeAsync(() =>
					{
						folderSettings.OnDefaultPreferencesChanged(WorkingDirectory, e.SettingName);
						UpdateSortAndGroupOptions();
					});
					await OrderFilesAndFoldersAsync();
					await ApplyFilesAndFoldersChangesAsync();
					break;
				case nameof(UserSettingsService.GeneralSettingsService.ShowFilterHeader):
					OnPropertyChanged(nameof(ShowFilterHeader));
					break;
			}
		}


		public void CancelLoadAndClearFiles()
		{
			Debug.WriteLine("CancelLoadAndClearFiles");
			activeLoadGeneration++;
			var wasLoading = IsLoadingItems;
			CancelPendingOperations(clearCollections: true);
			if (wasLoading && !isDisposed)
				ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete });
		}

		private void CancelPendingOperations(bool clearCollections)
		{
			CloseWatcher();
			CancelNetworkAvailabilityUpdate();
			IsNetworkDiscoveryInfoBarOpen = false;
			var previousLoad = addFilesCTS;
			addFilesCTS = new CancellationTokenSource();
			previousLoad.Cancel();
			IsLoadingItems = false;
			CancelExtendedPropertiesLoading();
			InvalidateGitStatusSnapshot();
			loadedDirectoryPath = null;
			currentDirectorySnapshotDirty = false;
			currentDirectorySnapshotSaved = false;
			win32SpecialAttributePaths = null;
			isCurrentDirectoryWin32Enumerated = false;
			currentDirectoryMayHaveCloudSync = false;
			currentDirectoryNetworkRoot = null;
			currentDirectoryIsNetwork = null;
			directoryKnownTaggedPaths = null;
			foreach (var key in thumbnailRetryDebounce.Keys)
			{
				// Only the thread that removes an entry may cancel/dispose it, otherwise
				// a concurrent retry continuation could touch an already disposed source
				if (thumbnailRetryDebounce.TryRemove(key, out var cts))
				{
					cts.Cancel();
					cts.Dispose();
				}
			}
			if (clearCollections)
			{
				if (filesAndFolders.Count >= 100)
					AppMemoryHelper.RequestTrim();
				filesAndFolders.Clear();
				FilesAndFolders.Clear();
				FoldersCount = 0;
			}
			CancelSearch();
		}

		public void CancelExtendedPropertiesLoading()
		{
			if (isDisposed)
				return;

			loadPropsCTS.Cancel();
			loadPropsCTS = new CancellationTokenSource();
			initialThumbnailLoads.Clear();

			// Release parked loads so they can observe the cancellation
			Interlocked.Exchange(ref scrollSettledTcs, null)?.TrySetResult();
		}

		private TaskCompletionSource? scrollSettledTcs;

		public bool IsScrollInFlight => scrollSettledTcs is not null;

		/// <summary>
		/// Parks extended-property loads while a scroll gesture is in flight and releases them when it settles.
		/// </summary>
		public void NotifyScrollStateChanged(bool isScrolling)
		{
			// The unsynchronized field update is only safe while all callers arrive on the UI dispatcher
			if (!dispatcherQueue.HasThreadAccess)
				throw new InvalidOperationException($"{nameof(NotifyScrollStateChanged)} must be called from the UI thread.");

			if (isScrolling)
				scrollSettledTcs ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			else
				Interlocked.Exchange(ref scrollSettledTcs, null)?.TrySetResult();
		}

		public void CancelExtendedPropertiesLoadingForItem(ListedItem item)
		{
			itemLoadQueue.TryUpdate(item.GetRequiredPath(), true, false);
		}

		/// <summary>
		/// Drops an off-screen item's images so their memory can be reclaimed; they reload when the item is realized again.
		/// </summary>
		public void ReleaseExtendedProperties(ListedItem item)
		{
			item.ItemPropertiesInitialized = false;
			item.FileImage = null;
			item.IconOverlay = null;
			item.ShieldIcon = null;
			if (!string.IsNullOrEmpty(item.ItemPath))
				initialThumbnailLoads.TryRemove(item.ItemPath, out _);
		}

		private bool _isSearchResults;
		public bool IsSearchResults
		{
			get => _isSearchResults;
			set
			{
				if (SetProperty(ref _isSearchResults, value))
				{
					if (!value)
						SearchHeaderTitle = string.Empty;
				}
			}
		}

		private string? _searchHeaderTitle;
		public string? SearchHeaderTitle
		{
			get => _searchHeaderTitle;
			set => SetProperty(ref _searchHeaderTitle, value);
		}

		public void UpdateEmptyTextType()
		{
			var isFolderEmpty = FilesAndFolders.Count == 0 && !IsLocationUnavailable;

			EmptyTextType = isFolderEmpty ? (IsSearchResults ? EmptyTextType.NoSearchResultsFound : EmptyTextType.FolderEmpty) : EmptyTextType.None;
		}

		public void UpdateNetworkAvailabilityInfoBar()
		{
			var workingDirectory = WorkingDirectory;
			if (!IsSearchResults && IsNetworkFolder(workingDirectory))
				QueueNetworkAvailabilityUpdate(workingDirectory);
			else
			{
				CancelNetworkAvailabilityUpdate();
				IsNetworkDiscoveryInfoBarOpen = false;
			}
		}

		private void QueueNetworkAvailabilityUpdate(string workingDirectory)
		{
			CancelNetworkAvailabilityUpdate();

			networkAvailabilityCTS = new CancellationTokenSource();
			IsNetworkDiscoveryInfoBarOpen = false;

			_ = UpdateNetworkAvailabilityInfoBarAsync(workingDirectory, networkAvailabilityCTS.Token);
		}

		private void CancelNetworkAvailabilityUpdate()
		{
			networkAvailabilityCTS?.Cancel();
			networkAvailabilityCTS?.Dispose();
			networkAvailabilityCTS = null;
		}

		private async Task UpdateNetworkAvailabilityInfoBarAsync(string workingDirectory, CancellationToken cancellationToken)
		{
			var availability = await NetworkService.GetNetworkAvailabilityAsync();
			if (cancellationToken.IsCancellationRequested)
				return;

			await dispatcherQueue.EnqueueOrInvokeAsync(() =>
			{
				if (cancellationToken.IsCancellationRequested ||
					IsSearchResults ||
					!string.Equals(WorkingDirectory, workingDirectory, StringComparison.OrdinalIgnoreCase))
				{
					return;
				}

				if (availability is null or NetworkAvailability.All)
				{
					IsNetworkDiscoveryInfoBarOpen = false;
					return;
				}

				NetworkAvailability = availability.Value;
				IsNetworkDiscoveryInfoBarOpen = true;
			});
		}

		private static bool IsNetworkFolder([NotNullWhen(true)] string? path)
		{
			return string.Equals(path, Constants.UserEnvironmentPaths.NetworkFolderPath, StringComparison.OrdinalIgnoreCase);
		}

		private string? _filesAndFoldersFilter;
		public string? FilesAndFoldersFilter
		{
			get => _filesAndFoldersFilter;
			set
			{
				if (SetProperty(ref _filesAndFoldersFilter, value))
				{
					FilesAndFolderFilterUpdated();
				}
			}
		}

		private void FilesAndFolderFilterUpdated()
		{
			if (filterDebounceCS is not null)
			{
				filterDebounceCS.Cancel();
				filterDebounceCS.Dispose();
			}

			filterDebounceCS = new CancellationTokenSource();
			var token = filterDebounceCS.Token;

			// filterDebounceCS is disposed on the next update, so the continuation must not register on its token.
			_ = Task.Delay(250, token)
				.ContinueWith(_ => ApplyFilesAndFoldersChangesAsync(), CancellationToken.None,
					TaskContinuationOptions.OnlyOnRanToCompletion,
					TaskScheduler.Default)
				.Unwrap();
		}


		private static bool MatchesFilter(ListedItem item, string? filter)
			=> string.IsNullOrEmpty(filter) || item.Name?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;

		// Apply changes immediately after manipulating on filesAndFolders completed
		public Task ApplyFilesAndFoldersChangesAsync()
			=> ApplyFilesAndFoldersChangesAsync(addFilesCTS.Token);

		private async Task ApplyFilesAndFoldersChangesAsync(CancellationToken cancellationToken, Action? initializeListing = null)
		{
			try
			{
				await bulkOperationSemaphore.WaitAsync(cancellationToken);

				var filter = FilesAndFoldersFilter;
				var isSemaphoreReleased = false;
				try
				{
					// Snapshot under the semaphore so a late apply reflects the current list, not a stale pre-lock copy;
					// concurrent watcher removals (e.g. emptying the Recycle Bin) otherwise leave the last item painted.
					var filesAndFoldersLocal = filesAndFolders?.ToList() ?? new List<ListedItem>();

					var displayedFilesAndFolders = string.IsNullOrEmpty(filter)
						? filesAndFoldersLocal
						: await Task.Run(() => filesAndFoldersLocal.Where(x => MatchesFilter(x, filter)).ToList(), cancellationToken);

					var displayedFoldersCount = displayedFilesAndFolders.Count(x => x.PrimaryItemAttribute == StorageItemTypes.Folder && !x.IsArchive);

					await dispatcherQueue.EnqueueOrInvokeAsync(() =>
					{
						try
						{
							if (cancellationToken.IsCancellationRequested)
								return;
							initializeListing?.Invoke();
							if (FilesAndFoldersFilter != filter)
								return;

							pendingSearchResults.Clear();
							FoldersCount = displayedFoldersCount;

							if (FilesAndFolders.IsGrouped)
							{
								FilesAndFolders.BeginBulkOperation();
								try
								{
									FilesAndFolders.Clear();
									FilesAndFolders.AddRange(displayedFilesAndFolders);
									OrderGroups(cancellationToken);
								}
								finally
								{
									FilesAndFolders.EndBulkOperation();
								}
							}
							else
							{
								FilesAndFolders.ApplyUngroupedSnapshot(displayedFilesAndFolders);
							}

							UpdateEmptyTextType();
							UpdateNetworkAvailabilityInfoBar();
							DirectoryInfoUpdated?.Invoke(this, EventArgs.Empty);
						}
						finally
						{
							isSemaphoreReleased = true;
							bulkOperationSemaphore.Release();
						}
					}, initializeListing is null
						? Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal
						: Microsoft.UI.Dispatching.DispatcherQueuePriority.High);

					// The semaphore will be released in UI thread
					isSemaphoreReleased = true;
				}
				finally
				{
					if (!isSemaphoreReleased)
						bulkOperationSemaphore.Release();
				}
			}
			catch (Exception ex)
			{
				// A newer load cancelled this one or disposed its token source, which is not worth reporting
				if (ex is not (OperationCanceledException or ObjectDisposedException))
					App.Logger.LogWarning(ex, ex.Message);
			}
		}

		private Task RequestSelectionAsync(List<ListedItem> itemsToSelect)
		{
			// Don't notify if shell page is not the active pane (eg. Dual Pane)
			// https://github.com/files-community/Files/issues/17427
			var activeShellViewModel = ContentPageContext.ShellPage?.ShellViewModel
				?? throw new InvalidOperationException("The active shell page is not available.");
			if (WorkingDirectory != activeShellViewModel.WorkingDirectory)
				return Task.CompletedTask;

			// Don't notify if there weren't listed items
			if (itemsToSelect is null || itemsToSelect.IsEmpty())
				return Task.CompletedTask;

			return dispatcherQueue.EnqueueOrInvokeAsync(() =>
			{
				OnSelectionRequestedEvent?.Invoke(this, itemsToSelect);
			});
		}

		private async Task OrderFilesAndFoldersAsync()
		{
			void OrderEntries()
			{
				if (filesAndFolders.Count <= 1)
					return;

				filesAndFolders.Sort(SortingHelper.GetComparison(
					folderSettings.DirectorySortOption,
					folderSettings.DirectorySortDirection,
					folderSettings.SortDirectoriesAlongsideFiles,
					folderSettings.SortFilesFirst, folderSettings.DirectorySortPropertyId));
			}

			await LoadColumnValuesAsync(
				folderSettings.DirectoryGroupOption == GroupOption.Property ? folderSettings.DirectoryGroupPropertyId : null,
				folderSettings.DirectorySortOption == SortOption.Property ? folderSettings.DirectorySortPropertyId : null);

			if (folderSettings.DirectorySortOption == SortOption.FileTag)
				await LoadFileTagsAsync();

			if (dispatcherQueue.HasThreadAccess)
			{
				await Task.Run(OrderEntries);
				return;
			}

			OrderEntries();
		}

		// Tags are otherwise only read for the rows that were shown
		private async Task LoadFileTagsAsync()
		{
			var items = filesAndFolders.Where(x => x.FileTags is null).ToList();
			if (items.Count == 0)
				return;

			var tags = await Task.Run(() => items.Select(x => FileTagsHelper.ReadFileTag(x.GetRequiredPath())).ToList());
			await dispatcherQueue.EnqueueOrInvokeAsync(() =>
			{
				for (var i = 0; i < items.Count; i++)
					items[i].FileTags ??= tags[i];
			});
		}

		private async Task LoadColumnValuesAsync(params string?[] columnIds)
		{
			var propertyIds = columnIds.Where(ColumnValueHelper.IsShellPropertyColumn).Distinct().Cast<string>().ToArray();
			var gitProperties = columnIds.Where(ColumnValueHelper.IsGitColumn)
				.Aggregate(GitProperties.None, (properties, id) => properties | (id == DetailsLayoutColumnIds.GitStatus ? GitProperties.Status : GitProperties.Commit));
			if (isDisposed || (propertyIds.Length == 0 && gitProperties is GitProperties.None))
				return;

			CancellationToken token;
			try
			{
				token = loadPropsCTS.Token;
			}
			catch (ObjectDisposedException)
			{
				return;
			}

			var items = filesAndFolders.ToList();
			await Task.WhenAll(
				ShellPropertyValueLoader.LoadAsync(items, propertyIds, token),
				LoadGitPropertiesAsync(items.OfType<IGitItem>().ToArray(), gitProperties, token));
		}

		private void OrderGroups(CancellationToken token = default)
		{
			var gps = FilesAndFolders.GroupedCollection?.Where(x => !x.IsSorted);
			if (gps is null)
				return;

			foreach (var gp in gps)
			{
				if (token.IsCancellationRequested)
					return;

				gp.Order(list => SortingHelper.OrderFileList(list, folderSettings.DirectorySortOption, folderSettings.DirectorySortDirection,
					folderSettings.SortDirectoriesAlongsideFiles, folderSettings.SortFilesFirst, folderSettings.DirectorySortPropertyId));
			}

			if (FilesAndFolders.GroupedCollection is null || FilesAndFolders.GroupedCollection.IsSorted)
				return;

			if (folderSettings.DirectoryGroupDirection == SortDirection.Ascending)
			{
				if (folderSettings.DirectoryGroupOption == GroupOption.Size)
					// Always show file sections below folders
					FilesAndFolders.GroupedCollection.Order(x => x.OrderBy(y => y.First().PrimaryItemAttribute != StorageItemTypes.Folder || y.First().IsArchive)
						.ThenBy(y => y.Model.SortIndexOverride).ThenBy(y => y.Model.Text));
				else
					FilesAndFolders.GroupedCollection.Order(x => x.OrderBy(y => y.Model.SortIndexOverride == GroupingHelper.EmptyPropertyGroupIndex).ThenBy(y => y.Model.SortIndexOverride).ThenBy(y => y.Model.Text));
			}
			else
			{
				if (folderSettings.DirectoryGroupOption == GroupOption.Size)
					// Always show file sections below folders
					FilesAndFolders.GroupedCollection.Order(x => x.OrderBy(y => y.First().PrimaryItemAttribute != StorageItemTypes.Folder || y.First().IsArchive)
						.ThenByDescending(y => y.Model.SortIndexOverride).ThenByDescending(y => y.Model.Text));
				else
					FilesAndFolders.GroupedCollection.Order(x => x.OrderBy(y => y.Model.SortIndexOverride == GroupingHelper.EmptyPropertyGroupIndex).ThenByDescending(y => y.Model.SortIndexOverride).ThenByDescending(y => y.Model.Text));
			}

			FilesAndFolders.GroupedCollection.IsSorted = true;
		}

		public async Task GroupOptionsUpdatedAsync(CancellationToken token)
		{
			try
			{
				// Conflicts will occur if re-grouping is run while items are still being enumerated,
				// so wait for enumeration to complete first
				await enumFolderSemaphore.WaitAsync(token);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			try
			{
				if (folderSettings.DirectoryGroupOption == GroupOption.Property)
					await LoadColumnValuesAsync(folderSettings.DirectoryGroupPropertyId);

				await bulkOperationSemaphore.WaitAsync(token);

				var isSemaphoreReleased = false;
				try
				{
					await dispatcherQueue.EnqueueOrInvokeAsync(() =>
					{
						try
						{
							if (token.IsCancellationRequested)
								return;

							FilesAndFolders.BeginBulkOperation();
							try
							{
								UpdateGroupOptions();
								currentDirectorySnapshotSaved = false;

								if (FilesAndFolders.IsGrouped)
								{
									FilesAndFolders.ResetGroups(token);
									if (!token.IsCancellationRequested)
										OrderGroups();
								}
							}
							finally
							{
								FilesAndFolders.EndBulkOperation();
							}
						}
						finally
						{
							isSemaphoreReleased = true;
							bulkOperationSemaphore.Release();
						}
					});

					// The semaphore will be released in UI thread
					isSemaphoreReleased = true;
				}
				finally
				{
					if (!isSemaphoreReleased)
						bulkOperationSemaphore.Release();
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, ex.Message);
			}
			finally
			{
				enumFolderSemaphore.Release();
			}
		}

		public Task ReloadItemGroupHeaderImagesAsync()
		{
			// This is needed to update the group icons for file type groups
			if (folderSettings.DirectoryGroupOption != GroupOption.FileType || FilesAndFolders.GroupedCollection is null)
				return Task.CompletedTask;

			return Task.Run(async () =>
			{
				foreach (var gp in FilesAndFolders.GroupedCollection.ToList())
				{
					var item = gp.FirstOrDefault()
						?? throw new InvalidOperationException("A file-type group does not contain an item.");

					var img = await GetItemTypeGroupIcon(item);
					await dispatcherQueue.EnqueueOrInvokeAsync(() =>
					{
						gp.Model.ImageSource = img;
					}, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
				}
			});
		}

		public void UpdateGroupOptions()
		{
			FilesAndFolders.ItemGroupKeySelector = GroupingHelper.GetItemGroupKeySelector(folderSettings.DirectoryGroupOption, folderSettings.DirectoryGroupByDateUnit, folderSettings.DirectoryGroupPropertyId);
			var groupInfoSelector = GroupingHelper.GetGroupInfoSelector(folderSettings.DirectoryGroupOption, folderSettings.DirectoryGroupByDateUnit, folderSettings.DirectoryGroupPropertyId);
			FilesAndFolders.GetGroupHeaderInfo = groupInfoSelector.Item1;
			FilesAndFolders.GetExtendedGroupHeaderInfo = groupInfoSelector.Item2;
		}

		private long activeLoadGeneration;
		private bool isLoadingItems = false;
		public bool IsLoadingItems
		{
			get => isLoadingItems;
			set => isLoadingItems = value;
		}

		private async Task<BitmapImage?> GetShieldIcon()
		{
			shieldIcon ??= await UIHelpers.GetShieldIconResource();

			return shieldIcon;
		}

		// The folder icon is shared by the initial rows, so warm it while navigation prepares the list.
		internal Task WarmFolderIconAsync() => iconCacheService.GetIconImageAsync(null, null, true, GetPreloadIconSize());

		/// <summary>Supplies an initial image on the UI thread as the item is realized.</summary>
		internal async Task ApplyInitialItemImageAsync(ListedItem item)
		{
			var cancellationToken = loadPropsCTS.Token;
			var iconSize = GetPreloadIconSize();
			var loadIfMissing = !IsScrollInFlight;
			BitmapImage? image = null;
			var checkedCachedThumbnail = false;

			if (loadIfMissing && iconSize >= 48 && !item.IsFolder && FileExtensionHelpers.IsImageFile(item.FileExtension) &&
				UserSettingsService.FoldersSettingsService.ShowThumbnails)
			{
				checkedCachedThumbnail = true;
				var cached = await FileThumbnailHelper.GetIconAsync(item.ItemPath, iconSize, false,
					IconOptions.ReturnThumbnailOnly | IconOptions.ReturnOnlyIfCached);
				if (cached is not null && !cancellationToken.IsCancellationRequested && item.FileImage is null)
					image = await cached.ToBitmapAsync();
			}

			if (cancellationToken.IsCancellationRequested || item.FileImage is not null)
				return;

			image ??= await iconCacheService.GetIconImageAsync(item.ItemPath, item.FileExtension, item.IsFolder, iconSize, loadIfMissing);
			if (image is not null && item.FileImage is null && !cancellationToken.IsCancellationRequested && iconSize == GetPreloadIconSize())
			{
				item.FileImage = image;
				if (!string.IsNullOrEmpty(item.ItemPath) && (checkedCachedThumbnail || (!item.IsFolder && !item.IsShortcut && !HasPerFileIcon(item.FileExtension))))
					initialThumbnailLoads[item.ItemPath] = (iconSize, checkedCachedThumbnail);
			}
			else if (checkedCachedThumbnail && !cancellationToken.IsCancellationRequested && !string.IsNullOrEmpty(item.ItemPath))
			{
				initialThumbnailLoads[item.ItemPath] = (iconSize, true);
			}
		}

		private uint GetPreloadIconSize()
			=> LayoutSizeKindHelper.GetIconSize(folderSettings.LayoutMode);

		private async Task LoadThumbnailAsync(ListedItem item, CancellationToken cancellationToken, bool scheduleTimerRetry = true)
		{
			var loadNonCachedThumbnail = false;
			var thumbnailSize = LayoutSizeKindHelper.GetIconSize(folderSettings.LayoutMode);
			var returnIconOnly = UserSettingsService.FoldersSettingsService.ShowThumbnails == false || thumbnailSize < 48;
			(uint IconSize, bool CheckedCachedThumbnail) initialLoad = default;
			var hasInitialImageForSize = !string.IsNullOrEmpty(item.ItemPath) &&
				initialThumbnailLoads.TryRemove(item.ItemPath, out initialLoad) &&
				initialLoad.IconSize == thumbnailSize;

			byte[]? result = null;
			var reuseInitialImage = false;

			// Non-cached thumbnails take longer to generate
			if (item.IsFolder || !FileExtensionHelpers.IsExecutableFile(item.FileExtension))
			{
				if (!returnIconOnly)
				{
					// ApplyInitialItemImageAsync already queried the thumbnail cache for image files at this size
					if (hasInitialImageForSize && initialLoad.CheckedCachedThumbnail && !item.IsFolder && FileExtensionHelpers.IsImageFile(item.FileExtension))
					{
						reuseInitialImage = item.FileImage is not null;
					}
					else
					{
						// Get cached thumbnail
						result = await FileThumbnailHelper.GetIconAsync(
								item.ItemPath,
								thumbnailSize,
								item.IsFolder,
								IconOptions.ReturnThumbnailOnly | IconOptions.ReturnOnlyIfCached);

						cancellationToken.ThrowIfCancellationRequested();
					}

					loadNonCachedThumbnail = true;
				}

				// A shared type icon is final for these items, so there is no per-path Shell lookup.
				var useSharedIcon = !item.IsFolder &&
					(loadNonCachedThumbnail && FileExtensionHelpers.IsImageFile(item.FileExtension) ||
					returnIconOnly && !item.IsShortcut && !HasPerFileIcon(item.FileExtension));

				if (result is null && useSharedIcon && hasInitialImageForSize && item.FileImage is not null)
					reuseInitialImage = true;

				if (result is null && !useSharedIcon)
				{
					// Get icon
					result = await FileThumbnailHelper.GetIconAsync(
							item.ItemPath,
							thumbnailSize,
							item.IsFolder,
							IconOptions.ReturnIconOnly);

					cancellationToken.ThrowIfCancellationRequested();
				}
			}
			else
			{
				// Get icon or thumbnail
				result = await FileThumbnailHelper.GetIconAsync(
						item.ItemPath,
						thumbnailSize,
						item.IsFolder,
						(returnIconOnly ? IconOptions.ReturnIconOnly : IconOptions.None));

				cancellationToken.ThrowIfCancellationRequested();
			}

			if (result is null && !reuseInitialImage)
			{
				await dispatcherQueue.EnqueueOrInvokeAsync(async () =>
				{
					if (cancellationToken.IsCancellationRequested)
						return;

					var image = await iconCacheService.GetIconImageAsync(item.ItemPath, item.FileExtension, item.IsFolder, thumbnailSize);
					if (image is not null && !cancellationToken.IsCancellationRequested)
						item.FileImage = image;
				}, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
				cancellationToken.ThrowIfCancellationRequested();
			}

			// Get icon overlay
			var iconOverlay = await FileThumbnailHelper.GetIconOverlayAsync(item.ItemPath, thumbnailSize, true);

			cancellationToken.ThrowIfCancellationRequested();

			if (result is not null || iconOverlay is not null)
			{
				await dispatcherQueue.EnqueueOrInvokeAsync(async () =>
				{
					if (result is not null)
					{
						var image = await result.ToBitmapAsync();
						if (image is not null)
							item.FileImage = image;
					}

					if (iconOverlay is not null)
					{
						item.IconOverlay = await iconOverlay.ToBitmapAsync();
						item.ShieldIcon = await GetShieldIcon();
					}
				}, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);

				cancellationToken.ThrowIfCancellationRequested();
			}

			if (loadNonCachedThumbnail)
			{
				// Get non-cached thumbnail asynchronously
				_ = Task.Run(async () =>
				{
					await loadThumbnailSemaphore.WaitAsync(cancellationToken);
					try
					{
						result = await FileThumbnailHelper.GetIconAsync(
								item.ItemPath,
								thumbnailSize,
								item.IsFolder,
								IconOptions.ReturnThumbnailOnly);
					}
					finally
					{
						loadThumbnailSemaphore.Release();
					}

					cancellationToken.ThrowIfCancellationRequested();

					if (result is null)
					{
						item.NeedsDelayedThumbnailLoad = true;

						// Some writers never emit a FILE_ACTION_MODIFIED event after finalizing the file, so the normal event-driven retry never fires.
						// Schedule a 2s timer as a fallback; the FILE_ACTION_MODIFIED handler cancels it if the event arrives first.
						if (scheduleTimerRetry)
						{
							var retryCts = new CancellationTokenSource();
							// Capture the token before publishing the source to the debounce map,
							// as another thread may remove and dispose it at any point afterwards
							var retryToken = retryCts.Token;
							if (thumbnailRetryDebounce.TryAdd(item.GetRequiredPath(), retryCts))
							{
								App.Logger.LogWarning("Thumbnail load failed [{Id}] '{Extension}'; scheduling 2s timer retry.", item.GetRequiredPath().GetHashCode(), Path.GetExtension(item.ItemPath));

								_ = Task.Delay(2000, retryToken)
									.ContinueWith(_ =>
									{
										// Skip if another thread already took ownership of the entry
										if (!thumbnailRetryDebounce.TryRemove(new KeyValuePair<string, CancellationTokenSource>(item.GetRequiredPath(), retryCts)))
											return Task.CompletedTask;

										retryCts.Dispose();

										App.Logger.LogInformation("Timer-based thumbnail retry firing [{Id}] '{Extension}'.", item.GetRequiredPath().GetHashCode(), Path.GetExtension(item.ItemPath));

										item.NeedsDelayedThumbnailLoad = false;
										return LoadThumbnailAsync(item, retryToken, scheduleTimerRetry: false);
									}, retryToken, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default)
									.Unwrap();
							}
							else
							{
								App.Logger.LogWarning("Thumbnail load failed [{Id}] '{Extension}'; mod-retry already pending, skipping timer.", item.GetRequiredPath().GetHashCode(), Path.GetExtension(item.ItemPath));
								retryCts.Dispose();
							}
						}
						else
						{
							App.Logger.LogWarning("Thumbnail load failed [{Id}] '{Extension}' on timer retry; awaiting next FILE_ACTION_MODIFIED.", item.GetRequiredPath().GetHashCode(), Path.GetExtension(item.ItemPath));
						}
					}
					else
					{
						await dispatcherQueue.EnqueueOrInvokeAsync(async () =>
						{
							// Assign FileImage property
							var image = await result.ToBitmapAsync();
							if (image is not null)
								item.FileImage = image;
						}, Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal);
					}
				}, cancellationToken);
			}
		}

		private static bool HasPerFileIcon(string? extension)
			=> extension is not null && _perFileIconExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);

		// Types whose icon is embedded in the file itself rather than shared by the extension
		private static readonly string[] _perFileIconExtensions = [".ico", ".cur", ".ani", ".scr", ".msc", ".appref-ms", ".lnk", ".url"];

		private static void SetFileTag(ListedItem item)
		{
			var dbInstance = FileTagsHelper.GetDbInstance();
			dbInstance.SetTags(item.GetRequiredPath(), item.FileFRN, item.FileTags ?? []);
		}

		private static ConcurrentDictionary<string, ulong?> LoadKnownTaggedPaths(string? directoryPath)
		{
			var result = new ConcurrentDictionary<string, ulong?>(StringComparer.OrdinalIgnoreCase);
			var dbInstance = FileTagsHelper.GetDbInstance();
			var entries = dbInstance.GetAllUnderPath(Path.IsPathRooted(directoryPath) ? directoryPath : null);
			foreach (var entry in entries)
			{
				if (!string.IsNullOrEmpty(entry.FilePath))
					result[entry.FilePath] = entry.Frn;
			}

			return result;
		}

		private bool HasKnownTagInDb(string itemPath, out ulong? existingFrn)
		{
			var knownTagsLazy = directoryKnownTaggedPaths;
			if (knownTagsLazy is not null)
			{
				var knownTags = knownTagsLazy.Value;
				if (!knownTags.IsEmpty && knownTags.TryGetValue(itemPath, out existingFrn))
					return true;

				existingFrn = null;
				return false;
			}

			existingFrn = null;
			return FileTagsHelper.GetDbInstance().GetTags(itemPath, null).Length > 0;
		}

		private Task<string[]> ReadFileTagAsync(string itemPath, CancellationToken token)
		{
			if (!dispatcherQueue.HasThreadAccess)
				return Task.FromResult(FileTagsHelper.ReadFileTag(itemPath));

			return Task.Run(() => FileTagsHelper.ReadFileTag(itemPath), token);
		}

		private Task<ulong?> GetFileFrnByPathAsync(string itemPath, CancellationToken token)
		{
			if (!dispatcherQueue.HasThreadAccess)
				return Task.FromResult(FileTagsHelper.GetFileFRN(itemPath));

			return Task.Run(() => FileTagsHelper.GetFileFRN(itemPath), token);
		}

		private static bool IsCloudSyncedStatus(CloudDriveSyncStatus status)
			=> status != CloudDriveSyncStatus.NotSynced && status != CloudDriveSyncStatus.Unknown;

		private static bool HasCloudOrReparseAttributes(string path)
			=> ((uint)Win32Helper.GetFileAttributes(path) & Win32StorageEnumerator.CloudOrReparseAttributeMask) != 0;

		private static bool IsPathEqualOrChildOf(string path, string root)
		{
			if (string.IsNullOrEmpty(root))
				return false;

			var trimmedRoot = root.TrimEnd('\\');
			if (trimmedRoot.Length == 0 || !path.StartsWith(trimmedRoot, StringComparison.OrdinalIgnoreCase))
				return false;

			return path.Length == trimmedRoot.Length || path[trimmedRoot.Length] == '\\';
		}

		private static bool IsPathUnderCloudDrive(string? path)
		{
			if (string.IsNullOrEmpty(path))
				return false;

			foreach (var drive in CloudDrivesManager.Drives)
			{
				if (drive.Path is { Length: > 0 } drivePath && IsPathEqualOrChildOf(path, drivePath))
					return true;
			}

			return false;
		}

		private static bool IsPathCloudDriveRootOrAncestor(string? path)
		{
			if (string.IsNullOrEmpty(path))
				return false;

			foreach (var drive in CloudDrivesManager.Drives)
			{
				if (drive.Path is { Length: > 0 } drivePath &&
					(IsPathEqualOrChildOf(path, drivePath) || IsPathEqualOrChildOf(drivePath, path)))
				{
					return true;
				}
			}

			return false;
		}

		private bool ShouldCheckCloudSyncStatus(string itemPath, bool isFolder)
		{
			if (IsSearchResults)
				return IsPathCloudDriveRootOrAncestor(itemPath) || HasCloudOrReparseAttributes(itemPath);

			if (!isCurrentDirectoryWin32Enumerated)
				return true;

			if (currentDirectoryMayHaveCloudSync || (enumeratedCloudSyncStatus is { } status && IsCloudSyncedStatus(status)))
				return true;

			if (win32SpecialAttributePaths is { IsEmpty: false } specialPaths && specialPaths.ContainsKey(itemPath))
				return true;

			return isFolder && IsPathCloudDriveRootOrAncestor(itemPath);
		}

		private Task<bool> IsNetworkItemAsync(string itemPath)
		{
			if (currentDirectoryIsNetwork is { } cachedIsNetwork && !string.IsNullOrEmpty(currentDirectoryNetworkRoot))
			{
				var itemRoot = Path.GetPathRoot(itemPath);
				if (string.Equals(itemRoot, currentDirectoryNetworkRoot, StringComparison.OrdinalIgnoreCase))
					return Task.FromResult(cachedIsNetwork);
			}

			return DriveHelpers.IsNetworkStorageItemAsync(itemPath);
		}

		private static bool CanRequireElevation(ListedItem item)
		{
			if (item.IsShortcut)
				return true;

			var ext = item.FileExtension;
			if (string.IsNullOrEmpty(ext))
				return false;

			return ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".msi", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".msc", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".msp", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".bat", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".com", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".scr", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".cpl", StringComparison.OrdinalIgnoreCase)
				|| ext.Equals(".reg", StringComparison.OrdinalIgnoreCase);
		}

		private static void ApplyContextualPropertyFromMetadata(ListedItem item)
		{
			switch (true)
			{
				case var _ when !string.IsNullOrEmpty(item.ImageDimensions):
					item.ContextualProperty = $"{Strings.PropertyDimensions.GetLocalizedResource()}: {item.ImageDimensions}";
					break;
				case var _ when !string.IsNullOrEmpty(item.MediaDuration):
					item.ContextualProperty = $"{Strings.PropertyDuration.GetLocalizedResource()}: {item.MediaDuration}";
					break;
				case var _ when !string.IsNullOrEmpty(item.FileVersion):
					item.ContextualProperty = $"{Strings.PropertyVersion.GetLocalizedResource()}: {item.FileVersion}";
					break;
				default:
					item.ContextualProperty = $"{Strings.Modified.GetLocalizedResource()}: {item.ItemDateModified}";
					break;
			}
		}

		private async Task LoadContextualPropertiesForCardsViewAsync(CancellationToken token)
		{
			try
			{
				var candidates = filesAndFolders.ToList();
				foreach (var item in candidates)
				{
					if (token.IsCancellationRequested || isDisposed || folderSettings.LayoutMode != FolderLayoutModes.CardsView)
						return;

					if (!item.ItemPropertiesInitialized || !string.IsNullOrEmpty(item.ContextualProperty))
						continue;

					var isFileLike = item.IsLibrary || item.PrimaryItemAttribute == StorageItemTypes.File || item.IsArchive;
					if (isFileLike && !item.IsShortcut && !FtpHelpers.IsFtpPath(item.ItemPath))
					{
						BaseStorageFile? file = await GetFileFromPathAsync(item.GetRequiredPath(), token);
						if (file is not null)
							await LoadExtendedFilePropertiesInBackgroundAsync(item, file, token);
					}
					else
					{
						await dispatcherQueue.EnqueueOrInvokeAsync(() =>
						{
							if (string.IsNullOrEmpty(item.ContextualProperty))
								item.ContextualProperty = $"{Strings.Modified.GetLocalizedResource()}: {item.ItemDateModified}";
						}, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
					}
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception)
			{
			}
		}

		private async Task RefreshCloudSyncStatusForInitializedItemsAsync(string directoryPath, CancellationToken token)
		{
			try
			{
				var candidates = filesAndFolders.ToList();
				foreach (var item in candidates)
				{
					if (token.IsCancellationRequested || isDisposed || !string.Equals(WorkingDirectory, directoryPath, StringComparison.OrdinalIgnoreCase))
						return;

					if (!item.ItemPropertiesInitialized || item.IsShortcut || FtpHelpers.IsFtpPath(item.ItemPath))
						continue;

					var itemPath = item.GetRequiredPath();
					var isFileLike = item.IsLibrary || item.PrimaryItemAttribute == StorageItemTypes.File || item.IsArchive;
					IStorageItem? storageItem = isFileLike
						? (await GetFileFromPathAsync(itemPath, token)).Result
						: (await GetFolderFromPathAsync(itemPath, token)).Result;

					if (storageItem is null)
						continue;

					var syncStatus = await CheckCloudDriveSyncStatusAsync(storageItem);
					token.ThrowIfCancellationRequested();
					if (!IsCloudSyncedStatus(syncStatus))
						continue;

					var syncStatusUI = CloudDriveSyncStatusUI.FromCloudDriveSyncStatus(syncStatus);
					await dispatcherQueue.EnqueueOrInvokeAsync(() =>
					{
						item.SyncStatusUI = syncStatusUI;
					}, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
				}
			}
			catch (OperationCanceledException)
			{
			}
			catch (Exception)
			{
			}
		}

		// Loads extended file properties off the critical path so a slow per-file read never blocks the row's essentials.
		private async Task LoadExtendedFilePropertiesInBackgroundAsync(ListedItem item, BaseStorageFile file, CancellationToken token)
		{
			try
			{
				var extraProperties = await GetExtraProperties(file);

				if (token.IsCancellationRequested)
					return;

				var properties = extraProperties?.Result;
				if (properties is null)
					return;

				await dispatcherQueue.EnqueueOrInvokeAsync(() =>
				{
					item.ImageDimensions = properties["System.Image.Dimensions"]?.ToString() ?? string.Empty;
					item.FileVersion = properties["System.FileVersion"]?.ToString() ?? string.Empty;
					item.MediaDuration = ulong.TryParse(properties["System.Media.Duration"]?.ToString(), out ulong duration)
							? TimeSpan.FromTicks((long)duration).ToString(@"hh\:mm\:ss")
							: string.Empty;

					ApplyContextualPropertyFromMetadata(item);
				},
				Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
			}
			catch (OperationCanceledException)
			{
				// Navigation or row recycling cancelled the deferred load
			}
			catch (Exception)
			{
				// Extended properties are best-effort; ignore failures reading them over the wire
			}
		}

		// This works for recycle bin as well as GetFileFromPathAsync/GetFolderFromPathAsync work
		// for file inside the recycle bin (but not on the recycle bin folder itself)
		public async Task LoadExtendedItemPropertiesAsync(ListedItem item)
		{
			if (item is null)
				return;

			if (isDisposed)
				return;

			var itemPath = item.GetRequiredPath();
			itemLoadQueue[itemPath] = false;

			var token = loadPropsCTS.Token;

			try
			{
				token.ThrowIfCancellationRequested();

				// Defer while a scroll gesture is in flight; flung-past items are canceled by their container's recycle before this resumes
				var settledTask = scrollSettledTcs?.Task;
				if (settledTask is not null)
				{
					await settledTask.WaitAsync(token);
					token.ThrowIfCancellationRequested();
				}

				if (itemLoadQueue.TryGetValue(itemPath, out var canceled) && canceled)
					return;

				item.ItemPropertiesInitialized = true;
				var wasSyncStatusLoaded = false;
				var loadGroupHeaderInfo = false;
				ImageSource? groupImage = null;
				GroupedCollection<ListedItem>? gp = null;

				try
				{
					var isFileTypeGroupMode = folderSettings.DirectoryGroupOption == GroupOption.FileType;
					BaseStorageFile? matchingStorageFile = null;
					if (item.Key is not null && FilesAndFolders.IsGrouped && FilesAndFolders.GetExtendedGroupHeaderInfo is not null)
					{
						gp = FilesAndFolders.GroupedCollection?.ToList().FirstOrDefault(x => x.Model.Key == item.Key);
						loadGroupHeaderInfo = gp is not null && !gp.Model.Initialized && gp.GetExtendedGroupHeaderInfo is not null;
					}

					token.ThrowIfCancellationRequested();
					await LoadThumbnailAsync(item, token);

					var isItemNetwork = await IsNetworkItemAsync(itemPath);

					token.ThrowIfCancellationRequested();
					var isFileLike = item.IsLibrary || item.PrimaryItemAttribute == StorageItemTypes.File || item.IsArchive;
					var isFtp = FtpHelpers.IsFtpPath(item.ItemPath);
					var isCardsView = folderSettings.LayoutMode == FolderLayoutModes.CardsView;
					var needsCloudSync = !isItemNetwork && !item.IsShortcut && !isFtp && ShouldCheckCloudSyncStatus(itemPath, !isFileLike);

					if (isFileLike)
					{
						if (!item.IsShortcut && !isFtp)
						{
							var needsExtraProperties = isCardsView;
							var needsStorageFile = needsCloudSync || needsExtraProperties;

							if (needsStorageFile)
								matchingStorageFile = await GetFileFromPathAsync(itemPath, token);

							if (!needsStorageFile || matchingStorageFile is not null)
							{
								token.ThrowIfCancellationRequested();

								// A network share or non-cloud local folder never needs a cloud placeholder round-trip
								var syncStatus = needsCloudSync && matchingStorageFile is not null
									? await CheckCloudDriveSyncStatusAsync(matchingStorageFile)
									: CloudDriveSyncStatus.Unknown;

								var fileTag = await ReadFileTagAsync(itemPath, token);
								var hasTags = fileTag.Length > 0;
								ulong? existingDbFrn = null;
								var wasInTagDb = !hasTags && HasKnownTagInDb(itemPath, out existingDbFrn);

								ulong? fileFRN = null;
								if (hasTags)
								{
									fileFRN = matchingStorageFile is not null
										? await FileTagsHelper.GetFileFRN(matchingStorageFile)
										: await GetFileFrnByPathAsync(itemPath, token);
								}
								else if (wasInTagDb)
								{
									fileFRN = existingDbFrn ?? (matchingStorageFile is not null
										? await FileTagsHelper.GetFileFRN(matchingStorageFile)
										: await GetFileFrnByPathAsync(itemPath, token));
								}

								// Extended properties open each file; only needed in CardsView and loaded in the background on a share
								var extraProperties = needsExtraProperties && !isItemNetwork && matchingStorageFile is not null
									? await GetExtraProperties(matchingStorageFile)
									: null;

								var syncStatusUI = needsCloudSync
									? CloudDriveSyncStatusUI.FromCloudDriveSyncStatus(syncStatus)
									: null;
								var isElevationRequired = !(syncStatusUI?.LoadSyncStatus ?? false) &&
									CanRequireElevation(item) &&
									(!dispatcherQueue.HasThreadAccess
										? CheckElevationRights(item)
										: await Task.Run(() => CheckElevationRights(item), token));

								token.ThrowIfCancellationRequested();

								var needsUiUpdate =
									syncStatusUI is not null ||
									item.SyncStatusUI.LoadSyncStatus ||
									item.FileTags is null ||
									hasTags ||
									wasInTagDb ||
									(fileFRN is not null && item.FileFRN != fileFRN) ||
									item.IsElevationRequired != isElevationRequired ||
									extraProperties is not null ||
									(isCardsView && string.IsNullOrEmpty(item.ContextualProperty));

								if (needsUiUpdate)
								{
									await dispatcherQueue.EnqueueOrInvokeAsync(() =>
									{
										var properties = extraProperties?.Result;
										if (extraProperties is not null && properties is null)
											throw new InvalidOperationException("A file-property lookup did not return properties.");

										if (syncStatusUI is not null)
											item.SyncStatusUI = syncStatusUI;
										else if (item.SyncStatusUI.LoadSyncStatus)
											item.SyncStatusUI = new CloudDriveSyncStatusUI();

										if (fileFRN is not null)
											item.FileFRN = fileFRN;

										if (hasTags || item.FileTags is null || item.FileTags.Length > 0)
											item.FileTags = hasTags ? fileTag : Array.Empty<string>();

										if (item.IsElevationRequired != isElevationRequired)
											item.IsElevationRequired = isElevationRequired;

										if (properties is not null)
										{
											item.ImageDimensions = properties["System.Image.Dimensions"]?.ToString() ?? string.Empty;
											item.FileVersion = properties["System.FileVersion"]?.ToString() ?? string.Empty;
											item.MediaDuration = ulong.TryParse(properties["System.Media.Duration"]?.ToString(), out ulong duration)
													? TimeSpan.FromTicks((long)duration).ToString(@"hh\:mm\:ss")
													: string.Empty;

											ApplyContextualPropertyFromMetadata(item);
										}
										else if (isCardsView && string.IsNullOrEmpty(item.ContextualProperty))
										{
											item.ContextualProperty = $"{Strings.Modified.GetLocalizedResource()}: {item.ItemDateModified}";
										}
									},
									Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
								}

								if (hasTags)
								{
									if (!dispatcherQueue.HasThreadAccess)
										SetFileTag(item);
									else
										await Task.Run(() => SetFileTag(item), token);

									directoryKnownTaggedPaths?.Value[itemPath] = fileFRN;
								}
								else if (wasInTagDb)
								{
									if (!dispatcherQueue.HasThreadAccess)
										FileTagsHelper.GetDbInstance().SetTags(itemPath, fileFRN, []);
									else
										await Task.Run(() => FileTagsHelper.GetDbInstance().SetTags(itemPath, fileFRN, []), token);

									directoryKnownTaggedPaths?.Value.TryRemove(itemPath, out _);
								}

								if (isItemNetwork && needsExtraProperties && matchingStorageFile is not null)
									_ = LoadExtendedFilePropertiesInBackgroundAsync(item, matchingStorageFile, token);

								wasSyncStatusLoaded = true;
							}
						}
					}
					else
					{
						if (!item.IsShortcut && !item.IsHiddenItem && !isFtp)
						{
							var needsDisplayNameCheck = !isCurrentDirectoryWin32Enumerated;
							var needsFolderExtraProperties = !isItemNetwork && (!isCurrentDirectoryWin32Enumerated || DriveHelpers.IsMtpPath(itemPath));
							var needsStorageFolder = needsDisplayNameCheck || needsCloudSync || needsFolderExtraProperties;

							BaseStorageFolder? matchingStorageFolder = null;
							if (needsStorageFolder)
								matchingStorageFolder = await GetFolderFromPathAsync(itemPath, token);

							if (!needsStorageFolder || matchingStorageFolder is not null)
							{
								if (needsDisplayNameCheck && matchingStorageFolder is not null &&
									matchingStorageFolder.DisplayName != item.Name &&
									!matchingStorageFolder.DisplayName.StartsWith("$R", StringComparison.Ordinal))
								{
									token.ThrowIfCancellationRequested();
									await dispatcherQueue.EnqueueOrInvokeAsync(() =>
									{
										item.ItemNameRaw = matchingStorageFolder.DisplayName;
									});
									await fileListCache.AddDisplayName(itemPath, matchingStorageFolder.DisplayName);
									if (folderSettings.DirectorySortOption == SortOption.Name && !isLoadingItems)
									{
										await OrderFilesAndFoldersAsync();
										await ApplyFilesAndFoldersChangesAsync();
									}
								}

								token.ThrowIfCancellationRequested();
								var syncStatus = needsCloudSync && matchingStorageFolder is not null
									? await CheckCloudDriveSyncStatusAsync(matchingStorageFolder)
									: CloudDriveSyncStatus.Unknown;

								var fileTag = await ReadFileTagAsync(itemPath, token);
								var hasTags = fileTag.Length > 0;
								ulong? existingDbFrn = null;
								var wasInTagDb = !hasTags && HasKnownTagInDb(itemPath, out existingDbFrn);

								ulong? fileFRN = null;
								if (hasTags)
								{
									fileFRN = matchingStorageFolder is not null
										? await FileTagsHelper.GetFileFRN(matchingStorageFolder)
										: await GetFileFrnByPathAsync(itemPath, token);
								}
								else if (wasInTagDb)
								{
									fileFRN = existingDbFrn ?? (matchingStorageFolder is not null
										? await FileTagsHelper.GetFileFRN(matchingStorageFolder)
										: await GetFileFrnByPathAsync(itemPath, token));
								}

								// Folder extended properties only carry removable non-filesystem drive details (e.g. MTP)
								var extraProperties = needsFolderExtraProperties && matchingStorageFolder is not null
									? await GetExtraProperties(matchingStorageFolder)
									: null;

								var syncStatusUI = needsCloudSync
									? CloudDriveSyncStatusUI.FromCloudDriveSyncStatus(syncStatus)
									: null;

								token.ThrowIfCancellationRequested();

								var needsUiUpdate =
									syncStatusUI is not null ||
									item.SyncStatusUI.LoadSyncStatus ||
									item.FileTags is null ||
									hasTags ||
									wasInTagDb ||
									(fileFRN is not null && item.FileFRN != fileFRN) ||
									extraProperties is not null ||
									(isCardsView && string.IsNullOrEmpty(item.ContextualProperty));

								if (needsUiUpdate)
								{
									await dispatcherQueue.EnqueueOrInvokeAsync(() =>
									{
										if (syncStatusUI is not null)
											item.SyncStatusUI = syncStatusUI;
										else if (item.SyncStatusUI.LoadSyncStatus)
											item.SyncStatusUI = new CloudDriveSyncStatusUI();

										if (fileFRN is not null)
											item.FileFRN = fileFRN;

										if (hasTags || item.FileTags is null || item.FileTags.Length > 0)
											item.FileTags = hasTags ? fileTag : Array.Empty<string>();

										if (extraProperties is not null)
										{
											var properties = extraProperties.Result
												?? throw new InvalidOperationException("A folder-property lookup did not return properties.");

											// Drive Storage Details
											if (properties["System.SFGAOFlags"] is uint attributesRaw &&
												properties["System.Capacity"] is ulong capacityRaw &&
												properties["System.FreeSpace"] is ulong freeSpaceRaw &&
												((SFGAO_FLAGS)attributesRaw).HasFlag(SFGAO_FLAGS.SFGAO_REMOVABLE) &&
												!((SFGAO_FLAGS)attributesRaw).HasFlag(SFGAO_FLAGS.SFGAO_FILESYSTEM))
											{
												var maxSpace = ByteSize.FromBytes(capacityRaw);
												var freeSpace = ByteSize.FromBytes(freeSpaceRaw);

												item.MaxSpace = maxSpace;
												item.SpaceUsed = maxSpace - freeSpace;
												item.FileSize = string.Format(Strings.DriveFreeSpaceAndCapacity.GetLocalizedResource(), freeSpace.ToSizeString(), maxSpace.ToSizeString());
												item.ShowDriveStorageDetails = true;
											}
										}
										else if (isCardsView && string.IsNullOrEmpty(item.ContextualProperty))
										{
											item.ContextualProperty = $"{Strings.Modified.GetLocalizedResource()}: {item.ItemDateModified}";
										}
									},
									Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
								}

								if (hasTags)
								{
									if (!dispatcherQueue.HasThreadAccess)
										SetFileTag(item);
									else
										await Task.Run(() => SetFileTag(item), token);

									directoryKnownTaggedPaths?.Value[itemPath] = fileFRN;
								}
								else if (wasInTagDb)
								{
									if (!dispatcherQueue.HasThreadAccess)
										FileTagsHelper.GetDbInstance().SetTags(itemPath, fileFRN, []);
									else
										await Task.Run(() => FileTagsHelper.GetDbInstance().SetTags(itemPath, fileFRN, []), token);

									directoryKnownTaggedPaths?.Value.TryRemove(itemPath, out _);
								}

								wasSyncStatusLoaded = true;
							}
						}
					}

					if (loadGroupHeaderInfo && isFileTypeGroupMode)
						groupImage = await GetItemTypeGroupIcon(item, matchingStorageFile);
				}
				catch (Exception)
				{
				}
				finally
				{
					if (!wasSyncStatusLoaded)
					{
						token.ThrowIfCancellationRequested();
						await FilesystemTasks.Wrap(async () =>
						{
							var isFtp = FtpHelpers.IsFtpPath(item.ItemPath);
							var fileTag = isFtp ? Array.Empty<string>() : await ReadFileTagAsync(itemPath, token);
							var hasTags = fileTag.Length > 0;
							ulong? existingDbFrn = null;
							var wasInTagDb = !hasTags && !isFtp && HasKnownTagInDb(itemPath, out existingDbFrn);
							var isCardsView = folderSettings.LayoutMode == FolderLayoutModes.CardsView;

							if (item.SyncStatusUI.LoadSyncStatus || item.FileTags is null || hasTags || wasInTagDb ||
								(isCardsView && string.IsNullOrEmpty(item.ContextualProperty)))
							{
								await dispatcherQueue.EnqueueOrInvokeAsync(() =>
								{
									// Reset cloud sync status icon
									if (item.SyncStatusUI.LoadSyncStatus)
										item.SyncStatusUI = new CloudDriveSyncStatusUI();

									if (hasTags || item.FileTags is null || item.FileTags.Length > 0)
										item.FileTags = hasTags ? fileTag : Array.Empty<string>();

									if (isCardsView && string.IsNullOrEmpty(item.ContextualProperty))
										item.ContextualProperty = $"{Strings.Modified.GetLocalizedResource()}: {item.ItemDateModified}";
								},
								Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
							}

							if (hasTags)
							{
								if (!dispatcherQueue.HasThreadAccess)
									SetFileTag(item);
								else
									await Task.Run(() => SetFileTag(item), token);

								directoryKnownTaggedPaths?.Value[itemPath] = item.FileFRN;
							}
							else if (wasInTagDb)
							{
								if (!dispatcherQueue.HasThreadAccess)
									FileTagsHelper.GetDbInstance().SetTags(itemPath, existingDbFrn ?? item.FileFRN, []);
								else
									await Task.Run(() => FileTagsHelper.GetDbInstance().SetTags(itemPath, existingDbFrn ?? item.FileFRN, []), token);

								directoryKnownTaggedPaths?.Value.TryRemove(itemPath, out _);
							}
						});
					}
					else
					{
						// Try loading thumbnail for cloud files in case they weren't cached the first time
						if (IsCloudSyncedStatus(item.SyncStatusUI.SyncStatus))
						{
							_ = Task.Run(async () =>
							{
								await Task.Delay(500);
								token.ThrowIfCancellationRequested();
								await LoadThumbnailAsync(item, token);
							});
						}
					}

					if (loadGroupHeaderInfo)
					{
						var group = gp
							?? throw new InvalidOperationException("The item group is unavailable while loading its header.");
						token.ThrowIfCancellationRequested();
						await SafetyExtensions.IgnoreExceptions(() =>
							dispatcherQueue.EnqueueOrInvokeAsync(() =>
							{
								group.Model.ImageSource = groupImage;
								group.InitializeExtendedGroupHeaderInfoAsync();
							}));
					}
				}
			}
			catch (OperationCanceledException)
			{
				item.ItemPropertiesInitialized = false;
			}
			finally
			{
				itemLoadQueue.TryRemove(itemPath, out _);
				await RefreshOutdatedTagGroupsAsync();
			}
		}

		// Regrouping recycles the rows and reloads their properties, so only regroup when an item is in the wrong group
		private Task RefreshOutdatedTagGroupsAsync()
		{
			if (!itemLoadQueue.IsEmpty() ||
				folderSettings.DirectoryGroupOption is not GroupOption.FileTag ||
				FilesAndFolders.ItemGroupKeySelector is not { } getGroupKey)
				return Task.CompletedTask;

			return FilesAndFolders.ToList().Any(x => x.Key != getGroupKey(x))
				? RefreshTagGroups()
				: Task.CompletedTask;
		}

		public async Task RefreshTagGroups()
		{
			if (FilesAndFolders.IsGrouped &&
				folderSettings.DirectoryGroupOption is GroupOption.FileTag &&
				itemLoadQueue.IsEmpty())
			{
				updateTagGroupCTS?.Cancel();
				updateTagGroupCTS = new();

				await GroupOptionsUpdatedAsync(updateTagGroupCTS.Token);
			}
		}

		public Task UpdateItemsTags(Dictionary<string, string[]> newTags)
		{
			currentDirectorySnapshotSaved = false;
			return dispatcherQueue.EnqueueOrInvokeAsync(() =>
			{
				int count = newTags.Count;
				foreach (var item in FilesAndFolders)
				{
					if (newTags.TryGetValue(item.GetRequiredPath(), out var tags))
					{
						item.FileTags = tags;
						if (--count == 0)
							break;
					}
				}
			},
			Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
		}

		private bool CheckElevationRights(ListedItem item)
		{
			var targetPath = (item as IShortcutItem)?.TargetPath;
			return WindowsSecurityService.IsElevationRequired(!string.IsNullOrEmpty(targetPath) ? targetPath : item.ItemPath);
		}

		private void InvalidateGitStatusSnapshot()
		{
			Volatile.Write(ref gitStatusSnapshot, null);
		}

		private static string? GetHumanizedGitStatus(ChangeKind? changeKind)
		{
			if (changeKind is null or ChangeKind.Ignored)
				return null;

			return changeKind switch
			{
				ChangeKind.Added => Strings.Added.GetLocalizedResource(),
				ChangeKind.Deleted => Strings.Deleted.GetLocalizedResource(),
				ChangeKind.Modified => Strings.Modified.GetLocalizedResource(),
				ChangeKind.Untracked => Strings.Untracked.GetLocalizedResource(),
				_ => null,
			};
		}

		private static GitStatusSnapshot? BuildGitStatusSnapshot(string workingDirectory, string repositoryPath)
		{
			using var repository = new Repository(repositoryPath);
			var repoRoot = repository.Info.WorkingDirectory;
			if (string.IsNullOrEmpty(repoRoot))
				return null;

			var dirRelativePath = Path.GetRelativePath(repoRoot, workingDirectory).Replace('\\', '/');
			if (dirRelativePath == ".")
				dirRelativePath = string.Empty;

			var statusByRelativePath = new Dictionary<string, ChangeKind>(StringComparer.Ordinal);
			var rootStatus = ChangeKind.Unmodified;
			var hasRootStatus = false;

			string[]? pathsToCompare = dirRelativePath.Length == 0 ? null : [dirRelativePath];
			foreach (TreeEntryChanges change in repository.Diff.Compare<TreeChanges>(
				repository.Commits.FirstOrDefault()?.Tree,
				DiffTargets.Index | DiffTargets.WorkingDirectory,
				pathsToCompare))
			{
				if (!hasRootStatus)
				{
					rootStatus = change.Status;
					hasRootStatus = true;
				}

				var changedPath = change.Path;
				statusByRelativePath.TryAdd(changedPath, change.Status);

				// Propagate first-seen change status up to ancestor folders to match per-item diff semantics
				int slashIndex = changedPath.LastIndexOf('/');
				while (slashIndex > 0)
				{
					var parentDir = changedPath[..slashIndex];
					if (!statusByRelativePath.TryAdd(parentDir, change.Status))
						break;

					slashIndex = parentDir.LastIndexOf('/');
				}
			}

			var submodules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var submodule in repository.Submodules)
			{
				if (!string.IsNullOrEmpty(submodule.Path))
					submodules.Add(submodule.Path.Replace('\\', '/').TrimEnd('/'));
			}

			return new GitStatusSnapshot
			{
				WorkingDirectory = workingDirectory,
				RepositoryPath = repositoryPath,
				RepositoryRoot = repoRoot,
				StatusByRelativePath = statusByRelativePath,
				SubmoduleRelativePaths = submodules,
				RootStatus = rootStatus,
			};
		}

		private static bool TryResolveStatusFromSnapshot(GitStatusSnapshot snapshot, string itemPath, out ChangeKind status)
		{
			var relativePath = Path.GetRelativePath(snapshot.RepositoryRoot, itemPath).Replace('\\', '/');
			if (relativePath == ".")
				relativePath = string.Empty;

			if (relativePath.StartsWith("..", StringComparison.Ordinal) || snapshot.SubmoduleRelativePaths.Contains(relativePath))
			{
				status = default;
				return false;
			}

			if (relativePath.Length == 0)
			{
				status = snapshot.RootStatus;
				return true;
			}

			status = snapshot.StatusByRelativePath.TryGetValue(relativePath, out var found)
				? found
				: ChangeKind.Unmodified;
			return true;
		}

		[WinRT.DynamicWindowsRuntimeCast(typeof(Style))]
		public async Task LoadGitPropertiesAsync(IGitItem gitItem)
		{
			var getStatus = EnabledGitProperties is (GitProperties.All or GitProperties.Status) &&
				!gitItem.StatusPropertiesInitialized;
			var getCommit = EnabledGitProperties is (GitProperties.All or GitProperties.Commit) &&
				!gitItem.CommitPropertiesInitialized;

			if (!getStatus && !getCommit)
				return;

			if (isDisposed)
				return;

			var token = loadPropsCTS.Token;
			var semaphoreEntered = false;
			var propertiesLoaded = false;
			if (getStatus)
				gitItem.StatusPropertiesInitialized = true;
			if (getCommit)
				gitItem.CommitPropertiesInitialized = true;
			pendingGitLoads.TryAdd(gitItem, 0);

			try
			{
				var itemPath = gitItem.ItemPath;
				if (string.IsNullOrEmpty(itemPath))
					return;

				var workingDir = WorkingDirectory;
				var dirGitRepo = GitDirectory;
				var canUseDirectorySnapshot = !IsSearchResults &&
					!string.IsNullOrEmpty(workingDir) &&
					!string.IsNullOrEmpty(dirGitRepo) &&
					IsPathEqualOrChildOf(itemPath, workingDir);

				GitItemModel? gitItemModel = null;

				if (canUseDirectorySnapshot && getStatus && !getCommit)
				{
					var snapshot = Volatile.Read(ref gitStatusSnapshot);
					if (snapshot is null ||
						!string.Equals(snapshot.WorkingDirectory, workingDir, StringComparison.OrdinalIgnoreCase) ||
						!string.Equals(snapshot.RepositoryPath, dirGitRepo, StringComparison.OrdinalIgnoreCase))
					{
						await gitPropertiesSemaphore.WaitAsync(token);
						semaphoreEntered = true;

						snapshot = Volatile.Read(ref gitStatusSnapshot);
						if (snapshot is null ||
							!string.Equals(snapshot.WorkingDirectory, workingDir, StringComparison.OrdinalIgnoreCase) ||
							!string.Equals(snapshot.RepositoryPath, dirGitRepo, StringComparison.OrdinalIgnoreCase))
						{
							snapshot = await Task.Run(() =>
							{
								token.ThrowIfCancellationRequested();
								return BuildGitStatusSnapshot(workingDir!, dirGitRepo!);
							}, token);

							if (snapshot is not null)
								Volatile.Write(ref gitStatusSnapshot, snapshot);
						}

						gitPropertiesSemaphore.Release();
						semaphoreEntered = false;
					}

					if (snapshot is not null && TryResolveStatusFromSnapshot(snapshot, itemPath, out var cachedStatus))
					{
						gitItemModel = new GitItemModel
						{
							Status = cachedStatus,
							StatusHumanized = GetHumanizedGitStatus(cachedStatus),
						};
					}
				}

				if (gitItemModel is null)
				{
					await gitPropertiesSemaphore.WaitAsync(token);
					semaphoreEntered = true;

					gitItemModel = await Task.Run(() =>
					{
						token.ThrowIfCancellationRequested();

						ChangeKind? snapshotStatus = null;
						if (canUseDirectorySnapshot && getStatus)
						{
							var snapshot = Volatile.Read(ref gitStatusSnapshot);
							if (snapshot is null ||
								!string.Equals(snapshot.WorkingDirectory, workingDir, StringComparison.OrdinalIgnoreCase) ||
								!string.Equals(snapshot.RepositoryPath, dirGitRepo, StringComparison.OrdinalIgnoreCase))
							{
								snapshot = BuildGitStatusSnapshot(workingDir!, dirGitRepo!);
								if (snapshot is not null)
									Volatile.Write(ref gitStatusSnapshot, snapshot);
							}

							if (snapshot is not null && TryResolveStatusFromSnapshot(snapshot, itemPath, out var resolved))
								snapshotStatus = resolved;
						}

						var repoPath = canUseDirectorySnapshot && snapshotStatus is not null
							? dirGitRepo
							: (GitHelpers.IsRepositoryEx(itemPath, out var discoveredRepo) ? discoveredRepo : null);
						if (string.IsNullOrEmpty(repoPath))
							return null;

						if (snapshotStatus is not null && !getCommit)
						{
							return new GitItemModel
							{
								Status = snapshotStatus,
								StatusHumanized = GetHumanizedGitStatus(snapshotStatus),
							};
						}

						using var repository = new Repository(repoPath);
						var model = GitHelpers.GetGitInformationForItem(
							repository,
							itemPath,
							getStatus: getStatus && snapshotStatus is null,
							getCommit: getCommit);

						if (snapshotStatus is not null)
						{
							return new GitItemModel
							{
								Status = snapshotStatus,
								StatusHumanized = GetHumanizedGitStatus(snapshotStatus),
								LastCommitDate = model.LastCommitDate,
								LastCommitMessage = model.LastCommitMessage,
								LastCommitAuthor = model.LastCommitAuthor,
								LastCommitSha = model.LastCommitSha,
								Path = model.Path,
							};
						}

						return model;
					}, token);
				}

				if (gitItemModel is null)
					return;

				token.ThrowIfCancellationRequested();

				var hasStatusChange = getStatus &&
					(gitItemModel.Status is ChangeKind.Added or ChangeKind.Deleted or ChangeKind.Modified or ChangeKind.Untracked ||
					gitItemModel.StatusHumanized is not null ||
					gitItem.UnmergedGitStatusIcon is not null ||
					gitItem.UnmergedGitStatusName is not null);

				if (hasStatusChange || getCommit)
				{
					await dispatcherQueue.EnqueueOrInvokeAsync(() =>
					{
						token.ThrowIfCancellationRequested();
						ApplyGitProperties(gitItem, gitItemModel, getStatus, getCommit);
					}, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
				}

				propertiesLoaded = true;
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Failed to load Git properties for '{ItemPath}'.", LogPathHelper.RedactPath(gitItem.ItemPath));
			}
			finally
			{
				if (!propertiesLoaded)
				{
					if (getStatus)
						gitItem.StatusPropertiesInitialized = false;
					if (getCommit)
						gitItem.CommitPropertiesInitialized = false;
				}

				pendingGitLoads.TryRemove(gitItem, out _);
				if (semaphoreEntered)
					gitPropertiesSemaphore.Release();
			}
		}

		private async Task LoadGitPropertiesAsync(IReadOnlyList<IGitItem> gitItems, GitProperties properties, CancellationToken token)
		{
			if (properties is GitProperties.None || isDisposed)
				return;

			(IGitItem Item, bool GetStatus, bool GetCommit)[] loads = [];
			var loaded = new HashSet<IGitItem>();
			var semaphoreEntered = false;
			try
			{
				await gitPropertiesSemaphore.WaitAsync(token);
				semaphoreEntered = true;

				// Items with a single load still waiting are read here too
				loads = gitItems
					.Select(gitItem => (Item: gitItem,
						GetStatus: properties is (GitProperties.All or GitProperties.Status) && (!gitItem.StatusPropertiesInitialized || pendingGitLoads.ContainsKey(gitItem)),
						GetCommit: properties is (GitProperties.All or GitProperties.Commit) && (!gitItem.CommitPropertiesInitialized || pendingGitLoads.ContainsKey(gitItem))))
					.Where(load => load.GetStatus || load.GetCommit)
					.ToArray();

				foreach (var (gitItem, getStatus, getCommit) in loads)
				{
					gitItem.StatusPropertiesInitialized |= getStatus;
					gitItem.CommitPropertiesInitialized |= getCommit;
				}

				if (loads.Length == 0)
					return;

				var models = await Task.Run(() =>
				{
					var repositories = new Dictionary<string, Repository>(StringComparer.OrdinalIgnoreCase);
					try
					{
						var results = new GitItemModel?[loads.Length];
						for (var i = 0; i < loads.Length; i++)
						{
							token.ThrowIfCancellationRequested();
							var (gitItem, getStatus, getCommit) = loads[i];
							if (!GitHelpers.IsRepositoryEx(gitItem.ItemPath, out var repositoryPath))
								continue;

							if (!repositories.TryGetValue(repositoryPath, out var repository))
								repositories[repositoryPath] = repository = new Repository(repositoryPath);

							results[i] = GitHelpers.GetGitInformationForItem(repository, gitItem.ItemPath, getStatus, getCommit);
						}

						return results;
					}
					finally
					{
						foreach (var repository in repositories.Values)
							repository.Dispose();
					}
				}, token);

				await dispatcherQueue.EnqueueOrInvokeAsync(() =>
				{
					for (var i = 0; i < loads.Length && !token.IsCancellationRequested; i++)
					{
						if (models[i] is { } model)
							ApplyGitProperties(loads[i].Item, model, loads[i].GetStatus, loads[i].GetCommit);

						loaded.Add(loads[i].Item);
					}
				}, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
			}
			catch (OperationCanceledException) when (token.IsCancellationRequested)
			{
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Failed to load Git properties.");
			}
			finally
			{
				foreach (var (gitItem, getStatus, getCommit) in loads.Where(load => !loaded.Contains(load.Item)))
				{
					if (getStatus)
						gitItem.StatusPropertiesInitialized = false;
					if (getCommit)
						gitItem.CommitPropertiesInitialized = false;
				}

				if (semaphoreEntered)
					gitPropertiesSemaphore.Release();
			}
		}

		[WinRT.DynamicWindowsRuntimeCast(typeof(Style))]
		private static void ApplyGitProperties(IGitItem gitItem, GitItemModel gitItemModel, bool getStatus, bool getCommit)
		{
			if (getStatus)
			{
				gitItem.UnmergedGitStatusIcon = gitItemModel.Status switch
				{
					ChangeKind.Added => (Microsoft.UI.Xaml.Style)Microsoft.UI.Xaml.Application.Current.Resources["App.ThemedIcons.Status.Added"],
					ChangeKind.Deleted => (Microsoft.UI.Xaml.Style)Microsoft.UI.Xaml.Application.Current.Resources["App.ThemedIcons.Status.Removed"],
					ChangeKind.Modified => (Microsoft.UI.Xaml.Style)Microsoft.UI.Xaml.Application.Current.Resources["App.ThemedIcons.Status.Modified"],
					ChangeKind.Untracked => (Microsoft.UI.Xaml.Style)Microsoft.UI.Xaml.Application.Current.Resources["App.ThemedIcons.Status.Removed"],
					_ => null,
				};
				gitItem.UnmergedGitStatusName = gitItemModel.StatusHumanized;
			}

			if (getCommit)
			{
				gitItem.GitLastCommitDate = gitItemModel.LastCommitDate;
				gitItem.GitLastCommitMessage = gitItemModel.LastCommitMessage;
				gitItem.GitLastCommitAuthor = gitItemModel.LastCommitAuthor;
				gitItem.GitLastCommitSha = gitItemModel.LastCommitSha is { Length: >= 7 } sha
					? sha[..7]
					: gitItemModel.LastCommitSha;
				gitItem.GitLastCommitFullSha = gitItemModel.LastCommitSha;
			}
		}

		private async Task<ImageSource?> GetItemTypeGroupIcon(ListedItem item, BaseStorageFile? matchingStorageItem = null)
		{
			ImageSource? groupImage = null;
			if (item.PrimaryItemAttribute != StorageItemTypes.Folder || item.IsArchive)
			{
				var result = await FileThumbnailHelper.GetIconAsync(
					item.ItemPath,
					Constants.ShellIconSizes.Large,
					false,
					IconOptions.ReturnIconOnly);

				if (result is not null && !item.IsShortcut)
					groupImage = await dispatcherQueue.EnqueueOrInvokeAsync(() => result.ToBitmapAsync(), Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);

				// The groupImage is null if loading icon from fulltrust process failed
				if (!item.IsShortcut && !item.IsHiddenItem && !FtpHelpers.IsFtpPath(item.ItemPath) && groupImage is null)
				{
					matchingStorageItem ??= await GetFileFromPathAsync(item.GetRequiredPath());

					if (matchingStorageItem is not null)
					{
						using StorageItemThumbnail? headerThumbnail = await FilesystemTasks.Wrap(() => matchingStorageItem.GetThumbnailAsync(ThumbnailMode.DocumentsView, 36, ThumbnailOptions.UseCurrentScale).AsTask());
						if (headerThumbnail is not null)
						{
							await dispatcherQueue.EnqueueOrInvokeAsync(async () =>
							{
								var bmp = new BitmapImage();
								await bmp.SetSourceAsync(headerThumbnail);
								groupImage = bmp;
							});
						}

					}
				}
			}
			// This prevents both the shortcut glyph and folder icon being shown
			else if (!item.IsShortcut)
			{
				await dispatcherQueue.EnqueueOrInvokeAsync(() => groupImage = new SvgImageSource(new Uri("ms-appx:///Assets/FolderIcon2.svg"))
				{
					RasterizePixelHeight = 128,
					RasterizePixelWidth = 128,
				}, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
			}

			return groupImage;
		}

		public void RefreshItems(string? previousDir, Action? postLoadCallback = null)
		{
			_ = RapidAddItemsToCollectionAsync(WorkingDirectory, previousDir, postLoadCallback);
		}

		private async Task RapidAddItemsToCollectionAsync(string? path, string? previousDir, Action? postLoadCallback)
		{
			if (isDisposed)
				return;

			var isExplicitRefresh = IsExplicitRefresh(path, previousDir);
			if (isExplicitRefresh)
				InvalidateDirectorySnapshot(path);
			else if (!currentDirectorySnapshotSaved)
				TrySaveCurrentDirectorySnapshot(nextPath: path);

			if (!isExplicitRefresh &&
				!string.IsNullOrEmpty(path) &&
				string.IsNullOrEmpty(FilesAndFoldersFilter) &&
				TryGetCompatibleDirectorySnapshot(path, out var cachedSnapshot))
			{
				await LoadCachedDirectoryAsync(path, previousDir, postLoadCallback, cachedSnapshot);
				return;
			}

			IsSearchResults = false;
			HasNoWatcher = false;
			IsLocationUnavailable = false;
			StopWatchingForLocationRestoration();

			var wasLoading = IsLoadingItems;
			CancelPendingOperations(clearCollections: true);

			if (string.IsNullOrEmpty(path))
			{
				activeLoadGeneration++;
				if (wasLoading && !isDisposed)
					ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete });
				return;
			}

			var loadGeneration = ++activeLoadGeneration;
			var completedNotified = false;
			IsLoadingItems = true;
			ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Starting });

			var cancellationToken = addFilesCTS.Token;
			try
			{
				await enumFolderSemaphore.WaitAsync(cancellationToken);
			}
			catch (OperationCanceledException)
			{
				if (loadGeneration == activeLoadGeneration)
				{
					IsLoadingItems = false;
					ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete });
				}
				return;
			}

			var updateFolderDetails = false;
			ListedItem? pendingFolderMetadata = null;
			try
			{
				cancellationToken.ThrowIfCancellationRequested();

				// Drop watcher work for the old directory.
				semaphoreCTS.Cancel();
				semaphoreCTS = new CancellationTokenSource();

				IsLoadingItems = true;

				filesAndFolders.Clear();

				ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.InProgress });

				var gitProbe = postLoadCallback is not null ? workingDirectoryGitProbe : null;
				if (path.ToLowerInvariant().EndsWith(ShellLibraryItem.EXTENSION, StringComparison.Ordinal))
				{
					if (gitProbe is not null)
						await ApplyGitProbeAsync(gitProbe, cancellationToken);

					if (App.LibraryManager.TryGetLibrary(path, out var library) && !library.IsEmpty)
					{
						var libItem = new LibraryItem(library);
						foreach (var folder in library.Folders)
						{
							var (win32, _) = await RapidAddItemsToCollectionAsync(folder, cancellationToken, libItem);
							updateFolderDetails |= win32;
						}
					}
				}
				else
				{
					(updateFolderDetails, pendingFolderMetadata) = await RapidAddItemsToCollectionAsync(path, cancellationToken, gitProbe: gitProbe);
				}

				cancellationToken.ThrowIfCancellationRequested();
				if (isCurrentDirectoryWin32Enumerated && currentDirectoryIsNetwork == false && IsCacheableLocalDirectoryPath(path))
				{
					loadedDirectoryPath = path;
					currentDirectorySnapshotDirty = false;
					currentDirectorySnapshotSaved = false;
				}
				completedNotified = true;
				IsLoadingItems = false;
				ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete, PreviousDirectory = previousDir, Path = path });
				TrySaveCurrentDirectorySnapshot();
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				return;
			}
			finally
			{
				try
				{
					if (!cancellationToken.IsCancellationRequested)
					{
						IsLoadingItems = false;
						DirectoryInfoUpdated?.Invoke(this, EventArgs.Empty);
					}
					if (!completedNotified && loadGeneration == activeLoadGeneration)
					{
						IsLoadingItems = false;
						ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete });
					}
				}
				finally
				{
					enumFolderSemaphore.Release();
				}
			}

			if (cancellationToken.IsCancellationRequested)
				return;

			postLoadCallback?.Invoke();
			try
			{
				// A newer navigation can start while the previous folder's adornments are loading.
				if (pendingFolderMetadata is not null)
				{
					await UpdateWin32FolderMetadataAsync(path, pendingFolderMetadata, cancellationToken);
					await FinishWin32DirectoryAsync(path, cancellationToken);
				}
				await UpdateFolderPresentationAsync(path, updateFolderDetails, cancellationToken);
				if (!cancellationToken.IsCancellationRequested &&
					!currentDirectorySnapshotDirty &&
					string.Equals(loadedDirectoryPath, path, StringComparison.OrdinalIgnoreCase))
				{
					TrySaveCurrentDirectorySnapshot();
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
			}
		}

		private enum ReconciliationStatus
		{
			Succeeded,
			RequiresNetworkAuth,
			Unavailable,
		}

		private sealed class ReconciliationResult
		{
			public required ReconciliationStatus Status { get; init; }
			public bool TimedOut { get; init; }
			public List<ListedItem>? Items { get; init; }
			public ConcurrentDictionary<string, byte>? SpecialAttributePaths { get; init; }
			public WIN32_FIND_DATA DirectoryFindData { get; init; }
			public bool HasGitResult { get; init; }
			public string? GitDirectory { get; init; }
			public bool IsValidGitDirectory { get; init; }
		}

		private async Task LoadCachedDirectoryAsync(string path, string? previousDir, Action? postLoadCallback, DirectorySnapshot snapshot)
		{
			IsSearchResults = false;
			HasNoWatcher = false;
			IsLocationUnavailable = false;
			StopWatchingForLocationRestoration();

			var gitProbe = postLoadCallback is not null ? workingDirectoryGitProbe : null;
			CancelPendingOperations(clearCollections: false);

			var loadGeneration = ++activeLoadGeneration;
			var completedNotified = false;
			IsLoadingItems = true;
			ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Starting });

			var cancellationToken = addFilesCTS.Token;
			var reconciliationTask = Task.Run(
				() => EnumerateLocalDirectoryForReconciliationAsync(path, gitProbe, snapshot.IsValidGitDirectory, cancellationToken));

			try
			{
				// Let BaseLayoutPage finish UpdateGroupOptions and UpdateCollectionViewSource before publishing
				// so CollectionViewSource.View.VectorChanged (HasItem) and item selection see the swap.
				await YieldToHighPriorityUiTurnAsync(cancellationToken);
				await enumFolderSemaphore.WaitAsync(cancellationToken);
			}
			catch (OperationCanceledException)
			{
				if (loadGeneration == activeLoadGeneration)
				{
					IsLoadingItems = false;
					ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete });
				}
				return;
			}

			try
			{
				cancellationToken.ThrowIfCancellationRequested();

				semaphoreCTS.Cancel();
				semaphoreCTS = new CancellationTokenSource();

				IsLoadingItems = true;
				ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.InProgress });

				var restoredItems = new List<ListedItem>(snapshot.Items);
				var needsSort =
					snapshot.SortOption != folderSettings.DirectorySortOption ||
					snapshot.SortDirection != folderSettings.DirectorySortDirection ||
					snapshot.SortDirectoriesAlongsideFiles != folderSettings.SortDirectoriesAlongsideFiles ||
					snapshot.SortFilesFirst != folderSettings.SortFilesFirst;
				if (needsSort && restoredItems.Count > 1)
				{
					restoredItems.Sort(SortingHelper.GetComparison(
						folderSettings.DirectorySortOption,
						folderSettings.DirectorySortDirection,
						folderSettings.SortDirectoriesAlongsideFiles,
						folderSettings.SortFilesFirst, folderSettings.DirectorySortPropertyId));
				}

				var iconSizeChanged = snapshot.IconSize != GetPreloadIconSize();
				for (int i = 0; i < restoredItems.Count; i++)
				{
					var item = restoredItems[i];
					if (iconSizeChanged || (item.ItemPropertiesInitialized && item.FileImage is null))
						item.ItemPropertiesInitialized = false;
				}

				isCurrentDirectoryWin32Enumerated = true;
				currentDirectoryNetworkRoot = Path.GetPathRoot(path);
				currentDirectoryIsNetwork = false;
				currentDirectoryMayHaveCloudSync = snapshot.MayHaveCloudSync;
				enumeratedCloudSyncStatus = snapshot.CloudSyncStatus;
				var restoredSpecialPaths = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
				if (snapshot.SpecialAttributePaths is { Count: > 0 })
				{
					foreach (var specialPath in snapshot.SpecialAttributePaths)
						restoredSpecialPaths.TryAdd(specialPath, 0);
				}
				win32SpecialAttributePaths = restoredSpecialPaths;
				directoryKnownTaggedPaths = new Lazy<ConcurrentDictionary<string, ulong?>>(
					() => LoadKnownTaggedPaths(path),
					LazyThreadSafetyMode.ExecutionAndPublication);

				currentStorageFolder = null;
				CurrentFolder = snapshot.CurrentFolder;
				GitDirectory = snapshot.GitDirectory;
				IsValidGitDirectory = snapshot.IsValidGitDirectory;
				DesktopIni = snapshot.DesktopIni;
				SolutionFilePath = snapshot.SolutionFilePath;

				filesAndFolders.Clear();
				filesAndFolders.AddRange(restoredItems);
				loadedDirectoryPath = path;
				currentDirectorySnapshotDirty = false;
				currentDirectorySnapshotSaved = true;

				await bulkOperationSemaphore.WaitAsync(cancellationToken);
				try
				{
					cancellationToken.ThrowIfCancellationRequested();
					pendingSearchResults.Clear();

					if (FilesAndFolders.IsGrouped)
					{
						FilesAndFolders.BeginBulkOperation();
						try
						{
							FilesAndFolders.Clear();
							FilesAndFolders.AddRange(restoredItems);
							OrderGroups(cancellationToken);
						}
						finally
						{
							FilesAndFolders.EndBulkOperation();
						}
					}
					else if (restoredItems.Count == 0)
					{
						FilesAndFolders.Clear();
					}
					else
					{
						FilesAndFolders.ApplyUngroupedSnapshot(restoredItems);
					}

					FoldersCount = snapshot.FoldersCount;
					UpdateEmptyTextType();
					UpdateNetworkAvailabilityInfoBar();
					CheckForBackgroundImage();
				}
				finally
				{
					bulkOperationSemaphore.Release();
				}

				PageTypeUpdated?.Invoke(this, new PageTypeUpdatedEventArgs()
				{
					IsTypeCloudDrive = snapshot.CloudSyncStatus is { } cachedSync && IsCloudSyncedStatus(cachedSync),
					IsTypeGitRepository = snapshot.IsValidGitDirectory,
				});

				cancellationToken.ThrowIfCancellationRequested();
				completedNotified = true;
				IsLoadingItems = false;
				ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete, PreviousDirectory = previousDir, Path = path });
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				return;
			}
			finally
			{
				try
				{
					if (!cancellationToken.IsCancellationRequested)
					{
						IsLoadingItems = false;
						DirectoryInfoUpdated?.Invoke(this, EventArgs.Empty);
					}
					if (!completedNotified && loadGeneration == activeLoadGeneration)
					{
						IsLoadingItems = false;
						ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete });
					}
				}
				finally
				{
					enumFolderSemaphore.Release();
				}
			}

			if (cancellationToken.IsCancellationRequested)
				return;

			postLoadCallback?.Invoke();

			try
			{
				await ReconcileCachedDirectoryAsync(path, snapshot, reconciliationTask, cancellationToken);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
			}
		}

		private async Task<ReconciliationResult?> EnumerateLocalDirectoryForReconciliationAsync(
			string path,
			Task<(string? Directory, bool HasHead)>? gitProbe,
			bool fallbackIsGitRepo,
			CancellationToken cancellationToken)
		{
			try
			{
				cancellationToken.ThrowIfCancellationRequested();

				var findTask = Task.Run(() =>
				{
					var isMappedDrive = false;
					try
					{
						isMappedDrive = new DriveInfo(path).DriveType == System.IO.DriveType.Network;
					}
					catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
					{
					}

					if (isMappedDrive)
						return (RequiresNetworkAuth: true, Handle: (Win32PInvoke.SafeFindHandle?)null, Data: default(WIN32_FIND_DATA));

					var handle = FindFirstFileExFromAppSafe(
						path + "\\*.*",
						FINDEX_INFO_LEVELS.FindExInfoBasic,
						out WIN32_FIND_DATA data,
						FINDEX_SEARCH_OPS.FindExSearchNameMatch,
						IntPtr.Zero,
						FIND_FIRST_EX_LARGE_FETCH);
					return (RequiresNetworkAuth: false, Handle: (Win32PInvoke.SafeFindHandle?)handle, Data: data);
				});

				(bool RequiresNetworkAuth, Win32PInvoke.SafeFindHandle? Handle, WIN32_FIND_DATA Data) opened;
				try
				{
					opened = await findTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
				}
				catch (TimeoutException)
				{
					_ = DisposeLateReconciliationHandleAsync(findTask);
					return new ReconciliationResult { Status = ReconciliationStatus.Unavailable, TimedOut = true };
				}
				catch (OperationCanceledException)
				{
					_ = DisposeLateReconciliationHandleAsync(findTask);
					return null;
				}

				if (opened.RequiresNetworkAuth)
				{
					opened.Handle?.Dispose();
					return new ReconciliationResult { Status = ReconciliationStatus.RequiresNetworkAuth };
				}

				if (opened.Handle is not { IsInvalid: false } handle)
				{
					opened.Handle?.Dispose();
					return new ReconciliationResult { Status = ReconciliationStatus.Unavailable };
				}

				using (handle)
				{
					var hasGitResult = false;
					string? gitDirectory = null;
					var isGitRepo = fallbackIsGitRepo;
					if (gitProbe is not null)
					{
						var git = await gitProbe.WaitAsync(cancellationToken).ConfigureAwait(false);
						hasGitResult = true;
						gitDirectory = git.Directory;
						isGitRepo = git.HasHead;
					}

					cancellationToken.ThrowIfCancellationRequested();

					var freshItems = new List<ListedItem>();
					var specialPaths = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
					var tail = await Win32StorageEnumerator.ListEntries(
						path,
						handle,
						opened.Data,
						cancellationToken,
						-1,
						isGitRepository: isGitRepo,
						intermediateAction: batch =>
						{
							freshItems.AddRange(batch);
							return Task.CompletedTask;
						},
						onSpecialAttributePath: specialPath => specialPaths.TryAdd(specialPath, 0)).ConfigureAwait(false);
					freshItems.AddRange(tail);

					cancellationToken.ThrowIfCancellationRequested();

					return new ReconciliationResult
					{
						Status = ReconciliationStatus.Succeeded,
						Items = freshItems,
						SpecialAttributePaths = specialPaths,
						DirectoryFindData = opened.Data,
						HasGitResult = hasGitResult,
						GitDirectory = gitDirectory,
						IsValidGitDirectory = isGitRepo,
					};
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				return null;
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, ex.Message);
				return null;
			}

			static async Task DisposeLateReconciliationHandleAsync(
				Task<(bool RequiresNetworkAuth, Win32PInvoke.SafeFindHandle? Handle, WIN32_FIND_DATA Data)> pending)
			{
				try
				{
					(await pending.ConfigureAwait(false)).Handle?.Dispose();
				}
				catch (Exception ex)
				{
					App.Logger.LogWarning(ex, ex.Message);
				}
			}
		}

		private async Task ReconcileCachedDirectoryAsync(
			string path,
			DirectorySnapshot snapshot,
			Task<ReconciliationResult?> reconciliationTask,
			CancellationToken cancellationToken)
		{
			var reconciled = await reconciliationTask;
			if (cancellationToken.IsCancellationRequested || isDisposed || !string.Equals(WorkingDirectory, path, StringComparison.OrdinalIgnoreCase))
				return;

			if (reconciled is null)
			{
				await FinishWin32DirectoryAsync(path, cancellationToken);
				return;
			}

			if (reconciled.Status == ReconciliationStatus.RequiresNetworkAuth)
			{
				InvalidateDirectorySnapshot(path);
				RefreshItems(null);
				return;
			}

			if (reconciled.Status == ReconciliationStatus.Unavailable)
			{
				InvalidateDirectorySnapshot(path);
				loadedDirectoryPath = null;
				filesAndFolders.Clear();
				if (reconciled.TimedOut)
					ShowLocationUnavailable(LocationUnavailableKind.DriveUnplugged);
				else
					ShowLocationInaccessibleOrMissing(path);
				var unavailableRoot = Path.GetPathRoot(path);
				if (!string.IsNullOrEmpty(unavailableRoot) && string.Equals(unavailableRoot, path, StringComparison.OrdinalIgnoreCase))
					_ = PromptToUnlockBitlockerIfLockedAsync(path, unavailableRoot);
				DirectoryInfoUpdated?.Invoke(this, EventArgs.Empty);
				return;
			}

			if (reconciled.HasGitResult &&
				(!string.Equals(GitDirectory, reconciled.GitDirectory, StringComparison.OrdinalIgnoreCase) ||
				IsValidGitDirectory != reconciled.IsValidGitDirectory))
			{
				GitDirectory = reconciled.GitDirectory;
				IsValidGitDirectory = reconciled.IsValidGitDirectory;
				DirectoryInfoUpdated?.Invoke(this, EventArgs.Empty);
			}

			var hasChanges = false;
			await enumFolderSemaphore.WaitAsync(cancellationToken);
			try
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (!string.Equals(WorkingDirectory, path, StringComparison.OrdinalIgnoreCase))
					return;

				if (reconciled.SpecialAttributePaths is not null)
					win32SpecialAttributePaths = reconciled.SpecialAttributePaths;
				currentDirectoryMayHaveCloudSync |= IsPathUnderCloudDrive(path) || HasCloudOrReparseAttributes(path);

				var freshItems = reconciled.Items ?? [];
				var currentItems = filesAndFolders.ToList();
				if (!AreDirectoryItemListsEquivalent(currentItems, freshItems, out var currentByPath))
				{
					var merged = new List<ListedItem>(freshItems.Count);
					for (int i = 0; i < freshItems.Count; i++)
					{
						var fresh = freshItems[i];
						if (currentByPath is not null &&
							!string.IsNullOrEmpty(fresh.ItemPath) &&
							currentByPath.TryGetValue(fresh.ItemPath, out var existing) &&
							IsDirectoryItemUnchanged(existing, fresh))
						{
							merged.Add(existing);
						}
						else
						{
							merged.Add(fresh);
						}
					}

					if (merged.Count > 1)
					{
						merged.Sort(SortingHelper.GetComparison(
							folderSettings.DirectorySortOption,
							folderSettings.DirectorySortDirection,
							folderSettings.SortDirectoriesAlongsideFiles,
							folderSettings.SortFilesFirst, folderSettings.DirectorySortPropertyId));
					}

					filesAndFolders.Clear();
					filesAndFolders.AddRange(merged);
					currentDirectorySnapshotSaved = false;
					hasChanges = true;
				}
			}
			finally
			{
				enumFolderSemaphore.Release();
			}

			if (hasChanges)
			{
				await ApplyFilesAndFoldersChangesAsync(cancellationToken);
				if (!cancellationToken.IsCancellationRequested && !currentDirectorySnapshotDirty)
					TrySaveCurrentDirectorySnapshot();
			}

			var currentFolder = CurrentFolder ?? CreateWin32CurrentFolder(path, reconciled.DirectoryFindData, snapshot.CurrentFolder.ItemNameRaw);
			CurrentFolder = currentFolder;
			await UpdateWin32FolderMetadataAsync(path, currentFolder, cancellationToken);
			await FinishWin32DirectoryAsync(path, cancellationToken);
			await UpdateFolderPresentationAsync(path, updateFolderDetails: true, cancellationToken);

			if (!cancellationToken.IsCancellationRequested &&
				!currentDirectorySnapshotDirty &&
				string.Equals(loadedDirectoryPath, path, StringComparison.OrdinalIgnoreCase))
			{
				TrySaveCurrentDirectorySnapshot();
			}
		}

		private async Task YieldToHighPriorityUiTurnAsync(CancellationToken cancellationToken)
		{
			var tcs = new TaskCompletionSource();
			using var registration = cancellationToken.Register(
				static state => ((TaskCompletionSource)state!).TrySetCanceled(),
				tcs);

			if (!dispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () => tcs.TrySetResult()))
				tcs.TrySetCanceled(cancellationToken);

			await tcs.Task;
		}

		private static bool IsCacheableLocalDirectoryPath([NotNullWhen(true)] string? path)
		{
			if (string.IsNullOrEmpty(path) || path.Length < 3)
				return false;

			if (!char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\')
				return false;

			if (!Path.IsPathFullyQualified(path))
				return false;

			if (LibraryManager.IsLibraryPath(path) ||
				ZipStorageFolder.IsZipPath(path) ||
				FtpHelpers.IsFtpPath(path) ||
				path.StartsWith(Constants.UserEnvironmentPaths.RecycleBinPath, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			if (CloudDrivesManager.Drives.FirstOrDefault(x => x.Text == "Box")?.Path?.TrimEnd('\\') is string boxFolder &&
				IsPathEqualOrChildOf(path, boxFolder))
			{
				return false;
			}

			return true;
		}

		private static string NormalizeLocalCacheKey(string path)
		{
			var normalized = path.Replace('/', '\\').TrimEnd('\\');
			return normalized.Length == 2 && normalized[1] == ':'
				? normalized + "\\"
				: normalized;
		}

		private static bool IsExplicitRefresh(string? path, string? previousDir)
		{
			if (string.IsNullOrEmpty(previousDir))
				return true;

			if (IsCacheableLocalDirectoryPath(path) && IsCacheableLocalDirectoryPath(previousDir))
				return string.Equals(NormalizeLocalCacheKey(previousDir), NormalizeLocalCacheKey(path), StringComparison.OrdinalIgnoreCase);

			return string.Equals(previousDir, path, StringComparison.OrdinalIgnoreCase);
		}

		private void TrySaveCurrentDirectorySnapshot(string? nextPath = null)
		{
			if (isDisposed || IsLoadingItems || IsSearchResults || IsLocationUnavailable || currentDirectorySnapshotDirty)
				return;

			if (!isCurrentDirectoryWin32Enumerated || currentDirectoryIsNetwork != false)
				return;

			if (!string.IsNullOrEmpty(FilesAndFoldersFilter))
				return;

			var dirPath = loadedDirectoryPath;
			if (!IsCacheableLocalDirectoryPath(dirPath) || CurrentFolder is not { } folder)
				return;

			var key = NormalizeLocalCacheKey(dirPath);
			if (IsCacheableLocalDirectoryPath(nextPath) &&
				string.Equals(key, NormalizeLocalCacheKey(nextPath), StringComparison.OrdinalIgnoreCase))
			{
				return;
			}

			var items = filesAndFolders.ToList();
			if (items.Count > MaxCachedItemsPerDirectory)
			{
				InvalidateDirectorySnapshot(dirPath);
				return;
			}

			var filesCount = 0;
			var foldersCount = 0;
			for (int i = 0; i < items.Count; i++)
			{
				var item = items[i];
				if (item.PrimaryItemAttribute == StorageItemTypes.Folder && !item.IsArchive)
					foldersCount++;
				else
					filesCount++;
			}

			HashSet<string>? specialPathsCopy = null;
			if (win32SpecialAttributePaths is { IsEmpty: false } specialPaths)
				specialPathsCopy = new HashSet<string>(specialPaths.Keys, StringComparer.OrdinalIgnoreCase);

			var foldersSettings = UserSettingsService.FoldersSettingsService;
			var snapshot = new DirectorySnapshot
			{
				DirectoryKey = key,
				DirectoryPath = dirPath,
				Items = items.Count == 0 ? [] : [.. items],
				CurrentFolder = folder,
				SortOption = folderSettings.DirectorySortOption,
				SortDirection = folderSettings.DirectorySortDirection,
				GroupOption = folderSettings.DirectoryGroupOption,
				GroupDirection = folderSettings.DirectoryGroupDirection,
				GroupByDateUnit = folderSettings.DirectoryGroupByDateUnit,
				ShowHiddenItems = foldersSettings.ShowHiddenItems,
				ShowProtectedSystemFiles = foldersSettings.ShowProtectedSystemFiles,
				ShowDotFiles = foldersSettings.ShowDotFiles,
				ShowFileExtensions = foldersSettings.ShowFileExtensions,
				AreAlternateStreamsVisible = foldersSettings.AreAlternateStreamsVisible,
				SortDirectoriesAlongsideFiles = folderSettings.SortDirectoriesAlongsideFiles,
				SortFilesFirst = folderSettings.SortFilesFirst,
				IsGitRepository = IsValidGitDirectory,
				GitDirectory = GitDirectory,
				IsValidGitDirectory = IsValidGitDirectory,
				FilesCount = filesCount,
				FoldersCount = foldersCount,
				IconSize = GetPreloadIconSize(),
				MayHaveCloudSync = currentDirectoryMayHaveCloudSync,
				CloudSyncStatus = enumeratedCloudSyncStatus,
				SpecialAttributePaths = specialPathsCopy,
				DesktopIni = DesktopIni,
				SolutionFilePath = SolutionFilePath,
			};

			PutDirectorySnapshot(snapshot);
			currentDirectorySnapshotSaved = true;
		}

		private void PutDirectorySnapshot(DirectorySnapshot snapshot)
		{
			lock (directoryCacheLock)
			{
				if (directorySnapshotMap.TryGetValue(snapshot.DirectoryKey, out var existingNode))
				{
					totalCachedSnapshotItems -= existingNode.Value.Items.Length;
					directorySnapshotLru.Remove(existingNode);
					directorySnapshotMap.Remove(snapshot.DirectoryKey);
				}

				if (snapshot.Items.Length > MaxCachedItemsPerDirectory)
					return;

				var newNode = directorySnapshotLru.AddFirst(snapshot);
				directorySnapshotMap[snapshot.DirectoryKey] = newNode;
				totalCachedSnapshotItems += snapshot.Items.Length;

				while (directorySnapshotLru.Count > MaxCachedDirectories ||
					(totalCachedSnapshotItems > MaxTotalCachedItems && directorySnapshotLru.Count > 1))
				{
					var oldest = directorySnapshotLru.Last!;
					directorySnapshotLru.RemoveLast();
					directorySnapshotMap.Remove(oldest.Value.DirectoryKey);
					totalCachedSnapshotItems -= oldest.Value.Items.Length;
				}
			}
		}

		private bool TryGetCompatibleDirectorySnapshot(string path, [NotNullWhen(true)] out DirectorySnapshot? snapshot)
		{
			snapshot = null;
			if (folderSettings.DirectorySortOption is SortOption.Property or SortOption.FileTag ||
				folderSettings.DirectoryGroupOption == GroupOption.Property || !IsCacheableLocalDirectoryPath(path))
				return false;

			var key = NormalizeLocalCacheKey(path);
			var foldersSettings = UserSettingsService.FoldersSettingsService;

			lock (directoryCacheLock)
			{
				if (!directorySnapshotMap.TryGetValue(key, out var node))
					return false;

				var candidate = node.Value;
				var isCompatible =
					candidate.ShowHiddenItems == foldersSettings.ShowHiddenItems &&
					candidate.ShowProtectedSystemFiles == foldersSettings.ShowProtectedSystemFiles &&
					candidate.ShowDotFiles == foldersSettings.ShowDotFiles &&
					candidate.ShowFileExtensions == foldersSettings.ShowFileExtensions &&
					candidate.AreAlternateStreamsVisible == foldersSettings.AreAlternateStreamsVisible &&
					(folderSettings.DirectoryGroupOption == GroupOption.None ||
						(candidate.GroupOption == folderSettings.DirectoryGroupOption &&
						candidate.GroupDirection == folderSettings.DirectoryGroupDirection &&
						candidate.GroupByDateUnit == folderSettings.DirectoryGroupByDateUnit));

				if (!isCompatible)
				{
					totalCachedSnapshotItems -= candidate.Items.Length;
					directorySnapshotLru.Remove(node);
					directorySnapshotMap.Remove(key);
					return false;
				}

				directorySnapshotLru.Remove(node);
				directorySnapshotLru.AddFirst(node);
				snapshot = candidate;
				return true;
			}
		}

		private void InvalidateDirectorySnapshot(string? path)
		{
			if (!IsCacheableLocalDirectoryPath(path))
				return;

			var key = NormalizeLocalCacheKey(path);
			lock (directoryCacheLock)
			{
				if (directorySnapshotMap.TryGetValue(key, out var node))
				{
					totalCachedSnapshotItems -= node.Value.Items.Length;
					directorySnapshotLru.Remove(node);
					directorySnapshotMap.Remove(key);
				}
			}
		}

		private void MarkCurrentDirectorySnapshotDirty(string? path)
		{
			currentDirectorySnapshotDirty = true;
			InvalidateDirectorySnapshot(path);
		}

		private void ClearDirectorySnapshotCache()
		{
			lock (directoryCacheLock)
			{
				directorySnapshotMap.Clear();
				directorySnapshotLru.Clear();
				totalCachedSnapshotItems = 0;
			}
		}

		private static bool AreDirectoryItemListsEquivalent(
			IReadOnlyList<ListedItem> currentItems,
			IReadOnlyList<ListedItem> freshItems,
			out Dictionary<string, ListedItem>? currentByPath)
		{
			if (currentItems.Count == 0 && freshItems.Count == 0)
			{
				currentByPath = null;
				return true;
			}

			var map = new Dictionary<string, ListedItem>(currentItems.Count, StringComparer.OrdinalIgnoreCase);
			var hasDuplicateCurrentPaths = false;
			for (int i = 0; i < currentItems.Count; i++)
			{
				var item = currentItems[i];
				if (string.IsNullOrEmpty(item.ItemPath) || !map.TryAdd(item.ItemPath, item))
					hasDuplicateCurrentPaths = true;
			}

			currentByPath = map;
			if (hasDuplicateCurrentPaths || currentItems.Count != freshItems.Count)
				return false;

			var seen = new HashSet<string>(freshItems.Count, StringComparer.OrdinalIgnoreCase);
			for (int i = 0; i < freshItems.Count; i++)
			{
				var fresh = freshItems[i];
				if (string.IsNullOrEmpty(fresh.ItemPath) ||
					!seen.Add(fresh.ItemPath) ||
					!map.TryGetValue(fresh.ItemPath, out var existing) ||
					!IsDirectoryItemUnchanged(existing, fresh))
				{
					return false;
				}
			}

			return seen.Count == map.Count;
		}

		private static bool IsDirectoryItemUnchanged(ListedItem existing, ListedItem fresh)
		{
			if (existing.GetType() != fresh.GetType() ||
				existing.PrimaryItemAttribute != fresh.PrimaryItemAttribute ||
				existing.IsHiddenItem != fresh.IsHiddenItem ||
				existing.IsArchive != fresh.IsArchive ||
				existing.IsShortcut != fresh.IsShortcut ||
				existing.ItemDateModifiedReal != fresh.ItemDateModifiedReal ||
				!string.Equals(existing.ItemNameRaw, fresh.ItemNameRaw, StringComparison.Ordinal))
			{
				return false;
			}

			// Non-archive folders have FileSizeBytes updated asynchronously by ISizeProvider rather than FindFirstFileEx
			var isNonArchiveFolder = existing.PrimaryItemAttribute == StorageItemTypes.Folder && !existing.IsArchive;
			if (!isNonArchiveFolder && existing.FileSizeBytes != fresh.FileSizeBytes)
				return false;

			return true;
		}

		private async Task ApplyGitProbeAsync(Task<(string? Directory, bool HasHead)> gitProbe, CancellationToken cancellationToken)
		{
			var state = await gitProbe;
			cancellationToken.ThrowIfCancellationRequested();
			GitDirectory = state.Directory;
			IsValidGitDirectory = state.HasHead;
		}

		private async Task<(bool Win32, ListedItem? PendingFolderMetadata)> RapidAddItemsToCollectionAsync(
			string? path, CancellationToken cancellationToken, LibraryItem? library = null,
			Task<(string? Directory, bool HasHead)>? gitProbe = null)
		{
			if (string.IsNullOrEmpty(path))
				return default;

			var stopwatch = new Stopwatch();
			stopwatch.Start();

			var isRecycleBin = path.StartsWith(Constants.UserEnvironmentPaths.RecycleBinPath, StringComparison.Ordinal);
			cancellationToken.ThrowIfCancellationRequested();
			var enumerated = await EnumerateItemsFromStandardFolderAsync(path, cancellationToken, library, gitProbe);
			cancellationToken.ThrowIfCancellationRequested();

			switch (enumerated)
			{
				case DirectoryEnumeration.LocalWin32:
					return (true, CurrentFolder);

				case DirectoryEnumeration.Win32:
					await FinishWin32DirectoryAsync(path, cancellationToken);
					break;

				// Enumerated with StorageFolder
				case DirectoryEnumeration.Storage:
					PageTypeUpdated?.Invoke(this, new PageTypeUpdatedEventArgs() { IsTypeCloudDrive = false, IsTypeRecycleBin = isRecycleBin });
					currentStorageFolder ??= await FilesystemTasks.Wrap(() => StorageFileExtensions.DangerousGetFolderWithPathFromPathAsync(path));
					if (!HasNoWatcher)
						_ = WatchForStorageFolderChangesAsync(currentStorageFolder?.Item);
					break;

				// Watch for changes using Win32 in Box Drive folder (#7428) and network drives (#5869)
				case DirectoryEnumeration.StorageWithWin32Watcher:
					PageTypeUpdated?.Invoke(this, new PageTypeUpdatedEventArgs() { IsTypeCloudDrive = false });
					if (!HasNoWatcher)
						WatchForWin32FolderChanges(path);
					break;

				default:
					break;
			}

			stopwatch.Stop();
			Debug.WriteLine($"Loading of items in {path} completed in {stopwatch.ElapsedMilliseconds} milliseconds.\n");
			return (enumerated == DirectoryEnumeration.Win32, null);
		}

		private async Task FinishWin32DirectoryAsync(string path, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (currentStorageFolder is null)
			{
				var folder = await FilesystemTasks.Wrap(() => StorageFileExtensions.DangerousGetFolderWithPathFromPathAsync(path));
				cancellationToken.ThrowIfCancellationRequested();
				currentStorageFolder = folder;
			}

			var syncStatus = enumeratedCloudSyncStatus ?? await CheckCloudDriveSyncStatusAsync(currentStorageFolder?.Item);
			cancellationToken.ThrowIfCancellationRequested();

			PageTypeUpdated?.Invoke(this, new PageTypeUpdatedEventArgs()
			{
				IsTypeCloudDrive = syncStatus != CloudDriveSyncStatus.NotSynced && syncStatus != CloudDriveSyncStatus.Unknown,
				IsTypeGitRepository = IsValidGitDirectory
			});

			cancellationToken.ThrowIfCancellationRequested();
			if (!HasNoWatcher)
				WatchForDirectoryChanges(path, syncStatus);
			if (IsValidGitDirectory)
				WatchForGitChanges();
		}

		public void CloseWatcher()
		{
			App.Logger.LogInformation($"CloseWatcher: aProcessQueueAction={aProcessQueueAction?.Status.ToString()}, gitProcessQueueAction={gitProcessQueueAction?.Status.ToString()}");

			watcher?.Dispose();
			watcher = null;

			aProcessQueueAction = null;
			gitProcessQueueAction = null;
			watcherCTS?.Cancel();
			watcherCTS = new CancellationTokenSource();
		}

		private async Task PromptToUnlockBitlockerIfLockedAsync(string path, string pathRoot)
		{
			try
			{
				var rootFolder = await FilesystemTasks.WrapNullable(() => StorageFileExtensions.DangerousGetFolderFromPathAsync(path));
				if (await FolderHelpers.CheckBitlockerStatusAsync(rootFolder, path))
					await ContextMenu.InvokeVerb("unlock-bde", pathRoot);
			}
			catch (Exception ex)
			{
				// Runs detached, so swallow: the property probe or the unlock-bde shell verb can throw (e.g. COMException)
				App.Logger.LogWarning(ex, ex.Message);
			}
		}

		private enum DirectoryEnumeration
		{
			Failed,
			Win32,
			LocalWin32,
			Storage,
			StorageWithWin32Watcher,
		}

		private async Task<DirectoryEnumeration> EnumerateItemsFromStandardFolderAsync(string path, CancellationToken cancellationToken, LibraryItem? library,
			Task<(string? Directory, bool HasHead)>? gitProbe)
		{
			var workingDirectory = WorkingDirectory
				?? throw new InvalidOperationException("The working directory has not been initialized.");
			enumeratedCloudSyncStatus = null;
			var tagScopePath = library is null ? path : null;
			directoryKnownTaggedPaths ??= new Lazy<ConcurrentDictionary<string, ulong?>>(
				() => LoadKnownTaggedPaths(tagScopePath),
				LazyThreadSafetyMode.ExecutionAndPublication);

			// Flag to use FindFirstFileExFromApp or StorageFolder enumeration - Use storage folder for Box Drive (#4629)
			var isBoxFolder = CloudDrivesManager.Drives.FirstOrDefault(x => x.Text == "Box")?.Path?.TrimEnd('\\') is string boxFolder && path.StartsWith(boxFolder);
			bool isWslDistro = path.StartsWith(@"\\wsl$\", StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\\wsl.localhost\", StringComparison.OrdinalIgnoreCase)
				|| path.Equals(@"\\wsl$", StringComparison.OrdinalIgnoreCase) || path.Equals(@"\\wsl.localhost", StringComparison.OrdinalIgnoreCase);
			bool isMtp = path.StartsWith(@"\\?\", StringComparison.Ordinal);
			bool isShellFolder = path.StartsWith(@"\\SHELL\", StringComparison.Ordinal);
			bool isNetwork = path.StartsWith(@"\\", StringComparison.Ordinal) &&
				!isMtp &&
				!isShellFolder &&
				!isWslDistro;
			bool isFtp = FtpHelpers.IsFtpPath(path);
			bool enumFromStorageFolder = isBoxFolder || isFtp;

			BaseStorageFolder? rootFolder = null;
			var requiresNetworkAuth = isNetwork;
			Win32PInvoke.SafeFindHandle? hFile = null;
			WIN32_FIND_DATA findData = default;
			int errorCode = 0;

			if (!isNetwork)
			{
				var find = Task.Run(FindLocalDirectory);
				if (library is null && path.Length > 3 && path[1] == ':' && Path.IsPathFullyQualified(path) && !enumFromStorageFolder)
				{
					var result = await PublishLocalWin32DirectoryAsync(path, find, gitProbe, cancellationToken);
					if (result.Published)
						return DirectoryEnumeration.LocalWin32;
					(requiresNetworkAuth, hFile, findData, errorCode) = result.Opened;
				}
				else
				{
					(requiresNetworkAuth, hFile, findData, errorCode) = await find.WithTimeoutAsync(TimeSpan.FromSeconds(5));
				}
			}

			if (requiresNetworkAuth)
			{
				if (!await NetworkService.AuthenticateNetworkShare(path, cancellationToken))
					return DirectoryEnumeration.Failed;

				if (!enumFromStorageFolder)
				{
					(hFile, findData, errorCode) = await Task.Run(FindDirectory)
						.WithTimeoutAsync(TimeSpan.FromSeconds(5));
				}
			}

			if (cancellationToken.IsCancellationRequested)
			{
				hFile?.Dispose();
				cancellationToken.ThrowIfCancellationRequested();
			}

			(bool RequiresNetworkAuth, Win32PInvoke.SafeFindHandle? Handle, WIN32_FIND_DATA Data, int Error) FindLocalDirectory()
			{
				var isMappedDrive = false;
				try
				{
					isMappedDrive = new DriveInfo(path).DriveType == System.IO.DriveType.Network;
				}
				catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
				{
				}

				if (isMappedDrive || enumFromStorageFolder)
					return (isMappedDrive, null, default, 0);

				var (handle, data, error) = FindDirectory();
				return (false, handle, data, error);
			}

			(Win32PInvoke.SafeFindHandle Handle, WIN32_FIND_DATA Data, int Error) FindDirectory()
			{
				var handle = FindFirstFileExFromAppSafe(
					path + "\\*.*",
					FINDEX_INFO_LEVELS.FindExInfoBasic,
					out WIN32_FIND_DATA data,
					FINDEX_SEARCH_OPS.FindExSearchNameMatch,
					IntPtr.Zero,
					FIND_FIRST_EX_LARGE_FETCH);
				return (handle, data, handle.IsInvalid ? Marshal.GetLastWin32Error() : 0);
			}

			if (gitProbe is not null)
			{
				try
				{
					await ApplyGitProbeAsync(gitProbe, cancellationToken);
				}
				catch
				{
					hFile?.Dispose();
					throw;
				}
			}

			if (!enumFromStorageFolder && hFile is not null && !hFile.IsInvalid)
			{
				// Enumerate with the handle opened above; rootFolder only used for Bitlocker
				currentStorageFolder = null;
			}
			else
			{
				var resolvedWorkingRoot = await EnsureWorkingRootAsync(cancellationToken);
				if (resolvedWorkingRoot is not null)
				{
					var res = await FilesystemTasks.Wrap(() => StorageFileExtensions.DangerousGetFolderWithPathFromPathAsync(path, resolvedWorkingRoot, currentStorageFolder));
					if (!res)
						return DirectoryEnumeration.Failed;

					var storageFolder = res.Result
						?? throw new InvalidOperationException("A successful folder lookup did not return a storage folder.");

					currentStorageFolder = storageFolder;
					rootFolder = storageFolder.Item;
					enumFromStorageFolder = true;
				}
				else
				{
					var res = await FilesystemTasks.Wrap(() => StorageFileExtensions.DangerousGetFolderWithPathFromPathAsync(path, null, currentStorageFolder));
					if (res)
					{
						var storageFolder = res.Result
							?? throw new InvalidOperationException("A successful folder lookup did not return a storage folder.");
						currentStorageFolder = storageFolder;
						rootFolder = storageFolder.Item;
					}
					else if (res == FileSystemStatusCode.Unauthorized)
					{
						ShowLocationInaccessibleOrMissing(path);

						return DirectoryEnumeration.Failed;
					}
					else if (res == FileSystemStatusCode.NotFound)
					{
						ShowLocationInaccessibleOrMissing(path);

						return DirectoryEnumeration.Failed;
					}
					else
					{
						ShowLocationUnavailable(LocationUnavailableKind.DriveUnplugged, res.ErrorCode.ToString());

						return DirectoryEnumeration.Failed;
					}
				}
			}

			var pathRoot = Path.GetPathRoot(path);
			if (Path.IsPathRooted(path) && pathRoot == path)
			{
				// Off the critical path: a locked drive fails enumeration anyway, so don't block the listing on the BitLocker probe.
				_ = PromptToUnlockBitlockerIfLockedAsync(path, pathRoot);
			}

			HasNoWatcher = isFtp || isWslDistro || isMtp || currentStorageFolder?.Item is ZipStorageFolder;

			if (enumFromStorageFolder)
			{
				// The handle from the open above is unused on the storage-folder path.
				hFile?.Dispose();

				var basicProps = await rootFolder?.GetBasicPropertiesAsync();
				var currentFolder = library ?? new ListedItem(rootFolder?.FolderRelativeId ?? string.Empty)
				{
					PrimaryItemAttribute = StorageItemTypes.Folder,
					ItemPropertiesInitialized = true,
					ItemNameRaw = rootFolder?.DisplayName ?? string.Empty,
					ItemDateModifiedReal = basicProps.DateModified,
					ItemType = rootFolder?.DisplayType ?? string.Empty,
					FileImage = null,
					LoadFileIcon = false,
					ItemPath = string.IsNullOrEmpty(rootFolder?.Path) ? currentStorageFolder?.Path ?? string.Empty : rootFolder.Path,
					FileSize = null,
					FileSizeBytes = 0,
				};

				if (library is null)
					currentFolder.ItemDateCreatedReal = rootFolder?.DateCreated ?? DateTimeOffset.Now;

				CurrentFolder = currentFolder;
				await EnumFromStorageFolderAsync(path, rootFolder, currentStorageFolder, cancellationToken);

				// Workaround for #7428
				return isBoxFolder ? DirectoryEnumeration.StorageWithWin32Watcher : DirectoryEnumeration.Storage;
			}
			else
			{
				var currentFolder = library ?? CreateWin32CurrentFolder(path, findData, rootFolder?.DisplayName);
				CurrentFolder = currentFolder;

				if (hFile is null)
				{
					ShowLocationUnavailable(LocationUnavailableKind.DriveUnplugged);

					return DirectoryEnumeration.Failed;
				}
				else if (hFile.IsInvalid)
				{
					hFile.Dispose();
					await EnumFromStorageFolderAsync(path, rootFolder, currentStorageFolder, cancellationToken);

					// errorCode == ERROR_ACCESS_DENIED
					if (filesAndFolders.Count == 0 && errorCode == 0x5)
					{
						ShowLocationInaccessibleOrMissing(path);

						return DirectoryEnumeration.Failed;
					}

					return DirectoryEnumeration.Storage;
				}
				else
				{
					currentDirectoryNetworkRoot = Path.GetPathRoot(path);
					currentDirectoryIsNetwork = isNetwork || requiresNetworkAuth;
					await Task.Run(() => EnumerateWin32ItemsAsync(path, hFile, findData, cancellationToken,
						gitProbe is not null ? IsValidGitDirectory : null));
					if (cancellationToken.IsCancellationRequested)
						return DirectoryEnumeration.Failed;

					await UpdateWin32FolderMetadataAsync(path, currentFolder, cancellationToken);
					return DirectoryEnumeration.Win32;
				}
			}
		}

		private async Task<(bool Published, (bool RequiresNetworkAuth, Win32PInvoke.SafeFindHandle? Handle, WIN32_FIND_DATA Data, int Error) Opened)>
			PublishLocalWin32DirectoryAsync(string path,
				Task<(bool RequiresNetworkAuth, Win32PInvoke.SafeFindHandle? Handle, WIN32_FIND_DATA Data, int Error)> find,
				Task<(string? Directory, bool HasHead)>? gitProbe, CancellationToken cancellationToken)
		{
			(bool RequiresNetworkAuth, Win32PInvoke.SafeFindHandle? Handle, WIN32_FIND_DATA Data, int Error) opened;
			try
			{
				opened = await find.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
			}
			catch (TimeoutException)
			{
				_ = DisposeLateDirectoryHandleAsync(find);
				return (false, default);
			}
			catch (OperationCanceledException)
			{
				_ = DisposeLateDirectoryHandleAsync(find);
				throw;
			}

			if (opened.RequiresNetworkAuth || opened.Handle is not { IsInvalid: false } handle)
				return (false, opened);

			using (handle)
			{
				var git = gitProbe is null ? default : await gitProbe.ConfigureAwait(false);
				cancellationToken.ThrowIfCancellationRequested();
				var folder = CreateWin32CurrentFolder(path, opened.Data, displayName: null);
				currentDirectoryNetworkRoot = Path.GetPathRoot(path);
				currentDirectoryIsNetwork = false;
				await EnumerateWin32ItemsAsync(path, handle, opened.Data, cancellationToken,
					gitProbe is null ? null : git.HasHead, () =>
					{
						currentStorageFolder = null;
						CurrentFolder = folder;
						if (gitProbe is not null)
						{
							GitDirectory = git.Directory;
							IsValidGitDirectory = git.HasHead;
						}
					}).ConfigureAwait(false);
				cancellationToken.ThrowIfCancellationRequested();
			}

			return (true, default);

			static async Task DisposeLateDirectoryHandleAsync(
				Task<(bool RequiresNetworkAuth, Win32PInvoke.SafeFindHandle? Handle, WIN32_FIND_DATA Data, int Error)> pending)
			{
				try
				{
					(await pending.ConfigureAwait(false)).Handle?.Dispose();
				}
				catch (Exception ex)
				{
					App.Logger.LogWarning(ex, ex.Message);
				}
			}
		}

		private async Task EnumerateWin32ItemsAsync(string path, Win32PInvoke.SafeFindHandle handle, WIN32_FIND_DATA data,
			CancellationToken cancellationToken, bool? isGitRepository, Action? initializeListing = null)
		{
			var specialPaths = win32SpecialAttributePaths ??= new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
			isCurrentDirectoryWin32Enumerated = true;
			currentDirectoryMayHaveCloudSync |= IsPathUnderCloudDrive(path) || HasCloudOrReparseAttributes(path);

			Task PublishBatch(List<ListedItem> batch, bool isFinal)
			{
				var initialize = initializeListing;
				initializeListing = null;
				return PublishDirectoryBatchAsync(batch, cancellationToken, isFinal, initialize);
			}

			var fileList = await Win32StorageEnumerator.ListEntries(path, handle, data, cancellationToken, -1,
				isGitRepository: isGitRepository,
				intermediateAction: batch => PublishBatch(batch, isFinal: false),
				onSpecialAttributePath: specialPath => specialPaths.TryAdd(specialPath, 0));
			await PublishBatch(fileList, isFinal: true);
		}

		private ListedItem CreateWin32CurrentFolder(string path, WIN32_FIND_DATA findData, string? displayName)
		{
			var itemModifiedDate = DateTime.Now;
			var itemCreatedDate = DateTime.Now;

			try
			{
				FileTimeToSystemTime(in findData.ftLastWriteTime, out var systemModifiedTimeOutput);
				itemModifiedDate = systemModifiedTimeOutput.ToDateTime();

				FileTimeToSystemTime(in findData.ftCreationTime, out SYSTEMTIME systemCreatedTimeOutput);
				itemCreatedDate = systemCreatedTimeOutput.ToDateTime();
			}
			catch (ArgumentException)
			{
			}

			var isHidden = (((FileAttributes)findData.dwFileAttributes & FileAttributes.Hidden) == FileAttributes.Hidden);
			var opacity = isHidden ? Constants.UI.DimItemOpacity : 1d;

			return new ListedItem(null)
			{
				PrimaryItemAttribute = StorageItemTypes.Folder,
				ItemPropertiesInitialized = true,
				ItemNameRaw = displayName ?? Path.GetFileName(path.TrimEnd('\\')),
				ItemDateModifiedReal = itemModifiedDate,
				ItemDateCreatedReal = itemCreatedDate,
				ItemType = folderTypeTextLocalized,
				FileImage = null,
				IsHiddenItem = isHidden,
				Opacity = opacity,
				LoadFileIcon = false,
				ItemPath = path,
				FileSize = null,
				FileSizeBytes = 0,
			};
		}

		private async Task UpdateWin32FolderMetadataAsync(string path, ListedItem folder, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (currentStorageFolder is null)
			{
				var storageFolder = await FilesystemTasks.Wrap(() => StorageFileExtensions.DangerousGetFolderWithPathFromPathAsync(path));
				cancellationToken.ThrowIfCancellationRequested();
				currentStorageFolder = storageFolder;
			}

			if (currentStorageFolder?.Item is not { } rootFolder)
				return;

			if (rootFolder.DisplayName is { } displayName)
				folder.ItemNameRaw = displayName;

			if (!string.Equals(path, Constants.UserEnvironmentPaths.RecycleBinPath, StringComparison.OrdinalIgnoreCase))
			{
				var syncStatus = await CheckCloudDriveSyncStatusAsync(rootFolder);
				cancellationToken.ThrowIfCancellationRequested();
				enumeratedCloudSyncStatus = syncStatus;
				folder.SyncStatusUI = CloudDriveSyncStatusUI.FromCloudDriveSyncStatus(syncStatus);
				if (IsCloudSyncedStatus(syncStatus) && !currentDirectoryMayHaveCloudSync)
				{
					currentDirectoryMayHaveCloudSync = true;
					_ = RefreshCloudSyncStatusForInitializedItemsAsync(path, loadPropsCTS.Token);
				}
			}
		}

		private async Task EnumFromStorageFolderAsync(string path, BaseStorageFolder? rootFolder, StorageFolderWithPath? currentStorageFolder, CancellationToken cancellationToken)
		{
			isCurrentDirectoryWin32Enumerated = false;
			if (rootFolder is null)
				return;

			// Null when a concurrent navigation or dispose cleared the context; this enumeration is stale
			if (currentStorageFolder is null)
				return;

			if (rootFolder is IPasswordProtectedItem ppis)
				ppis.PasswordRequestedCallback = async (item) =>
				{
					await dispatcherQueue.EnqueueOrInvokeAsync(() => ShowLocationUnavailable(LocationUnavailableKind.PasswordRequired));

					return await UIFilesystemHelpers.RequestPassword(item);
				};

			try
			{
				await Task.Run(async () =>
				{
					List<ListedItem> finalList = await UniversalStorageEnumerator.ListEntries(
						rootFolder,
						currentStorageFolder,
						cancellationToken,
						-1,
						batch => PublishDirectoryBatchAsync(batch, cancellationToken, isFinal: false));
					await PublishDirectoryBatchAsync(finalList, cancellationToken, isFinal: true);
				}, cancellationToken);

				IsLocationUnavailable = false;
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) // Password dialog dismissed
			{
				ShowLocationUnavailable(LocationUnavailableKind.PasswordRequired);
			}

			if (rootFolder is IPasswordProtectedItem ppiu)
				ppiu.PasswordRequestedCallback = null;
		}

		private async Task PublishDirectoryBatchAsync(List<ListedItem> batch, CancellationToken cancellationToken, bool isFinal,
			Action? initializeListing = null)
		{
			if (cancellationToken.IsCancellationRequested || !isFinal && batch.Count == 0)
				return;

			filesAndFolders.AddRange(batch);
			if (isFinal || filesAndFolders.Count <= 10_000)
				await OrderFilesAndFoldersAsync();

			await ApplyFilesAndFoldersChangesAsync(cancellationToken, initializeListing);
		}

		private async Task UpdateFolderPresentationAsync(string path, bool updateFolderDetails, CancellationToken cancellationToken)
		{
			if (cancellationToken.IsCancellationRequested)
				return;

			var entries = filesAndFolders.ToList();
			List<IniSectionDataItem>? desktopIni = null;
			string? solutionPath = null;
			if (updateFolderDetails)
			{
				(desktopIni, solutionPath) = await Task.Run(() =>
				{
					var ini = WindowsIniService.GetData(Path.Combine(path, "desktop.ini"));
					var solution = entries.FirstOrDefault(item =>
						FileExtensionHelpers.HasExtension(item.FileExtension, ".sln", ".slnx"))?.ItemPath;
					return (ini, solution);
				});
			}

			await dispatcherQueue.EnqueueOrInvokeAsync(() =>
			{
				if (cancellationToken.IsCancellationRequested || path != WorkingDirectory)
					return;

				if (updateFolderDetails)
				{
					DesktopIni = desktopIni;
					SolutionFilePath = solutionPath;
					CheckForBackgroundImage();
				}
				AdaptiveLayoutHelpers.ApplyAdaptativeLayout(folderSettings, DesktopIni, entries);
			}, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
		}

		public void CheckForBackgroundImage()
		{
			if (WorkingDirectory == "Home" || WorkingDirectory == "ReleaseNotes" || WorkingDirectory == "Settings")
			{
				FolderBackgroundImageSource = null;
				return;
			}

			var filesAppSection = DesktopIni?.FirstOrDefault(x => x.SectionName == "FilesApp");
			if (filesAppSection is null || folderSettings.LayoutMode is FolderLayoutModes.ColumnView)
			{
				FolderBackgroundImageSource = null;
				return;
			}

			// Image source
			var backgroundImage = filesAppSection.Parameters.FirstOrDefault(x => x.Key == "Files_BackgroundImage").Value;
			if (string.IsNullOrEmpty(backgroundImage))
			{
				FolderBackgroundImageSource = null;
				return;
			}
			else
			{
				try
				{
					FolderBackgroundImageSource = new BitmapImage
					{
						UriSource = new Uri(new Uri(Path.Combine(WorkingDirectory ?? string.Empty, "desktop.ini")), backgroundImage),
						CreateOptions = BitmapCreateOptions.IgnoreImageCache
					};
				}
				catch (Exception ex)
				{
					// Handle errors with setting the URI
					App.Logger.LogWarning(ex, ex.Message);
				}
			}

			// Opacity
			var backgroundOpacity = filesAppSection.Parameters.FirstOrDefault(x => x.Key == "Files_BackgroundOpacity").Value;
			if (float.TryParse(backgroundOpacity, out var opacity))
				FolderBackgroundImageOpacity = opacity;
			else
				FolderBackgroundImageOpacity = 1f;

			// Stretch
			var backgroundFit = filesAppSection.Parameters.FirstOrDefault(x => x.Key == "Files_BackgroundFit").Value;
			if (Enum.TryParse<Stretch>(backgroundFit, out var fit))
				FolderBackgroundImageFit = fit;
			else
				FolderBackgroundImageFit = Stretch.UniformToFill;

			// Vertical alignment
			var verticalAlignment = filesAppSection.Parameters.FirstOrDefault(x => x.Key == "Files_BackgroundVerticalAlignment").Value;
			if (Enum.TryParse<VerticalAlignment>(verticalAlignment, out var vAlignment))
				FolderBackgroundImageVerticalAlignment = vAlignment;
			else
				FolderBackgroundImageVerticalAlignment = VerticalAlignment.Center;

			// Horizontal alignment
			var horizontalAlignment = filesAppSection.Parameters.FirstOrDefault(x => x.Key == "Files_BackgroundHorizontalAlignment").Value;
			if (Enum.TryParse<HorizontalAlignment>(horizontalAlignment, out var hAlignment))
				FolderBackgroundImageHorizontalAlignment = hAlignment;
			else
				FolderBackgroundImageHorizontalAlignment = HorizontalAlignment.Center;
		}

		public async Task<CloudDriveSyncStatus> CheckCloudDriveSyncStatusAsync(IStorageItem? item)
		{
			int? syncStatus = null;
			if (item is BaseStorageFile file && file.Properties is not null)
			{
				var extraProperties = await FilesystemTasks.Wrap(() => file.Properties.RetrievePropertiesAsync((string[])["System.FilePlaceholderStatus"]).AsTask());
				if (extraProperties)
				{
					var properties = extraProperties.Result
						?? throw new InvalidOperationException("A successful file-property lookup did not return properties.");
					syncStatus = (int?)(uint?)properties["System.FilePlaceholderStatus"];
				}
			}
			else if (item is BaseStorageFolder folder && folder.Properties is not null)
			{
				var extraProperties = await FilesystemTasks.Wrap(() => folder.Properties.RetrievePropertiesAsync((string[])["System.FilePlaceholderStatus", "System.FileOfflineAvailabilityStatus"]).AsTask());
				if (extraProperties)
				{
					var properties = extraProperties.Result
						?? throw new InvalidOperationException("A successful folder-property lookup did not return properties.");
					syncStatus = (int?)(uint?)properties["System.FileOfflineAvailabilityStatus"];

					// If no FileOfflineAvailabilityStatus, check FilePlaceholderStatus
					syncStatus ??= (int?)(uint?)properties["System.FilePlaceholderStatus"];
				}
			}

			if (syncStatus is null || !Enum.IsDefined(typeof(CloudDriveSyncStatus), syncStatus))
				return CloudDriveSyncStatus.Unknown;

			return (CloudDriveSyncStatus)syncStatus;
		}

		private async Task<FilesystemResult<IDictionary<string, object>>?> GetExtraProperties(IStorageItem matchingStorageItem)
		{
			if (matchingStorageItem is BaseStorageFile file && file.Properties != null)
				return await FilesystemTasks.Wrap(() => file.Properties.RetrievePropertiesAsync((string[])["System.Image.Dimensions", "System.Media.Duration", "System.FileVersion"]).AsTask());

			else if (matchingStorageItem is BaseStorageFolder folder && folder.Properties != null)
				return await FilesystemTasks.Wrap(() => folder.Properties.RetrievePropertiesAsync((string[])["System.FreeSpace", "System.Capacity", "System.SFGAOFlags"]).AsTask());

			return null;
		}

		private async Task WatchForStorageFolderChangesAsync(BaseStorageFolder? rootFolder)
		{
			if (rootFolder is null)
				return;

			await Task.Run(() =>
			{
				var options = new QueryOptions()
				{
					FolderDepth = FolderDepth.Shallow,
					IndexerOption = IndexerOption.OnlyUseIndexerAndOptimizeForIndexedProperties
				};

				options.SetPropertyPrefetch(PropertyPrefetchOptions.None, null);
				options.SetThumbnailPrefetch(ThumbnailMode.ListView, 0, ThumbnailOptions.ReturnOnlyIfCached);

				if (rootFolder.AreQueryOptionsSupported(options))
				{
					var itemQueryResult = rootFolder.CreateItemQueryWithOptions(options).ToStorageItemQueryResult()
						?? throw new InvalidOperationException("The folder query could not be converted to a storage query.");

					itemQueryResult.ContentsChanged += ItemQueryResult_ContentsChanged;

					// Just get one item to start getting notifications
					var watchedItemsOperation = itemQueryResult.GetItemsAsync(0, 1);

					watcherCTS.Token.Register(() =>
					{
						itemQueryResult.ContentsChanged -= ItemQueryResult_ContentsChanged;
						watchedItemsOperation?.Cancel();
					});
				}
			});
		}

		private void WatchForWin32FolderChanges(string? folderPath)
		{
			if (!Directory.Exists(folderPath))
				return;

			// NOTE: Suppressed NullReferenceException caused by EnableRaisingEvents
			SafetyExtensions.IgnoreExceptions(() =>
			{
				watcher = new FileSystemWatcher
				{
					Path = folderPath,
					Filter = "*.*",
					NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName
				};

				watcher.Created += DirectoryWatcher_Changed;
				watcher.Deleted += DirectoryWatcher_Changed;
				watcher.Renamed += DirectoryWatcher_Changed;
				watcher.EnableRaisingEvents = true;
			}, App.Logger);
		}

		private async void DirectoryWatcher_Changed(object sender, FileSystemEventArgs e)
		{
			Debug.WriteLine($"Directory watcher event: {e.ChangeType}, {e.FullPath}");
			MarkCurrentDirectorySnapshotDirty(WorkingDirectory);

			await dispatcherQueue.EnqueueOrInvokeAsync(() =>
			{
				RefreshItems(null);
			});
		}

		private async void ItemQueryResult_ContentsChanged(IStorageQueryResultBase sender, object args)
		{
			// Query options have to be reapplied otherwise old results are returned
			var options = new QueryOptions()
			{
				FolderDepth = FolderDepth.Shallow,
				IndexerOption = IndexerOption.OnlyUseIndexerAndOptimizeForIndexedProperties
			};

			options.SetPropertyPrefetch(PropertyPrefetchOptions.None, null);
			options.SetThumbnailPrefetch(ThumbnailMode.ListView, 0, ThumbnailOptions.ReturnOnlyIfCached);

			sender.ApplyNewQueryOptions(options);

			await dispatcherQueue.EnqueueOrInvokeAsync(() =>
			{
				RefreshItems(null);
			});
		}

		private void WatchForDirectoryChanges(string path, CloudDriveSyncStatus syncStatus)
		{
			// Enumeration is fire-and-forget; don't set up a watcher on a disposed view model.
			if (isDisposed)
				return;

			Debug.WriteLine($"WatchForDirectoryChanges: {path}");
			var hWatchDir = Win32PInvoke.CreateFileFromApp(path, 1, 1 | 2 | 4,
				IntPtr.Zero, 3, (uint)Win32PInvoke.File_Attributes.BackupSemantics | (uint)Win32PInvoke.File_Attributes.Overlapped, IntPtr.Zero);
			if (hWatchDir.ToInt64() == -1)
				return;

			var hasSyncStatus = syncStatus != CloudDriveSyncStatus.NotSynced && syncStatus != CloudDriveSyncStatus.Unknown;

			aProcessQueueAction ??= Task.Run(() => ProcessOperationQueueAsync(watcherCTS.Token, hasSyncStatus));

			var aWatcherAction = Windows.System.Threading.ThreadPool.RunAsync((x) =>
			{
				var buff = new byte[4096];
				var rand = Guid.NewGuid();
				var notifyFilters = FILE_NOTIFY_CHANGE_DIR_NAME | FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_LAST_WRITE | FILE_NOTIFY_CHANGE_SIZE;

				if (hasSyncStatus)
					notifyFilters |= FILE_NOTIFY_CHANGE_ATTRIBUTES;

				if (UserSettingsService.FoldersSettingsService.AreAlternateStreamsVisible)
					notifyFilters |= FILE_NOTIFY_CHANGE_STREAM_NAME | FILE_NOTIFY_CHANGE_STREAM_SIZE | FILE_NOTIFY_CHANGE_STREAM_WRITE;

				var overlapped = new NativeOverlapped();
				using var eventHandle = PInvoke.CreateEvent(null, false, false, null);
				overlapped.EventHandle = eventHandle.DangerousGetHandle();
				const uint INFINITE = 0xFFFFFFFF;

				while (x.Status != AsyncStatus.Canceled)
				{
					unsafe
					{
						fixed (byte* pBuff = buff)
						{
							ref var notifyInformation = ref Unsafe.As<byte, FILE_NOTIFY_INFORMATION>(ref buff[0]);
							if (x.Status != AsyncStatus.Canceled)
							{
								PInvoke.ReadDirectoryChanges(
									new Windows.Win32.Foundation.HANDLE(hWatchDir),
									pBuff,
									4096,
									false,
									(Windows.Win32.Storage.FileSystem.FILE_NOTIFY_CHANGE)notifyFilters,
									null,
									&overlapped,
									null);
							}
							else
							{
								break;
							}

							Debug.WriteLine("waiting: {0}", rand);
							if (x.Status == AsyncStatus.Canceled)
								break;

							var rc = WaitForSingleObjectEx(overlapped.EventHandle, INFINITE, true);
							Debug.WriteLine("wait done: {0}", rand);

							uint offset = 0;
							ref var notifyInfo = ref Unsafe.As<byte, FILE_NOTIFY_INFORMATION>(ref buff[offset]);
							if (x.Status == AsyncStatus.Canceled)
								break;

							do
							{
								notifyInfo = ref Unsafe.As<byte, FILE_NOTIFY_INFORMATION>(ref buff[offset]);
								string? FileName = null;
								unsafe
								{
									fixed (char* name = notifyInfo.FileName)
									{
										FileName = Path.Combine(path, new string(name, 0, (int)notifyInfo.FileNameLength / 2));
									}
								}

								uint action = notifyInfo.Action;

								Debug.WriteLine("action: {0}", action);

								operationQueue.Enqueue((action, FileName));

								offset += notifyInfo.NextEntryOffset;
							}
							while (notifyInfo.NextEntryOffset != 0 && x.Status != AsyncStatus.Canceled);

							MarkCurrentDirectorySnapshotDirty(path);
							operationEvent.Set();

							//ResetEvent(overlapped.hEvent);
							Debug.WriteLine("Task running...");
						}
					}
				}

				operationQueue.Clear();

				Debug.WriteLine("aWatcherAction done: {0}", rand);
			});

			watcherCTS.Token.Register(() =>
			{
				if (aWatcherAction is not null)
				{
					aWatcherAction?.Cancel();

					// Prevent duplicate execution of this block
					aWatcherAction = null;

					Debug.WriteLine("watcher canceled");
				}

				CancelIoEx(hWatchDir, IntPtr.Zero);
				CloseHandle(hWatchDir);
			});

			var cancellationToken = watcherCTS.Token;
			_ = Task.Run(() => QueueItemsAddedWhileLoading(path, cancellationToken));
		}

		// The watcher starts after the enumeration, so items added in between raise no notification
		private void QueueItemsAddedWhileLoading(string path, CancellationToken cancellationToken)
		{
			const uint FILE_ACTION_ADDED = 0x00000001;

			// A slow share shouldn't be listed a second time
			if (DriveHelpers.IsNetworkPath(path))
				return;

			SafetyExtensions.IgnoreExceptions(() =>
			{
				var loadedPaths = filesAndFolders.ToList().Select(x => x.GetRequiredPath()).ToHashSet(StringComparer.OrdinalIgnoreCase);
				var showHiddenItems = UserSettingsService.FoldersSettingsService.ShowHiddenItems;

				var addedPaths = new DirectoryInfo(path)
					.EnumerateFileSystemInfos()
					.Where(x => showHiddenItems || !x.Attributes.HasFlag(FileAttributes.Hidden))
					.Select(x => Path.Combine(path, x.Name))
					.Where(x => !loadedPaths.Contains(x))
					.ToList();

				if (addedPaths.Count == 0 || cancellationToken.IsCancellationRequested)
					return;

				foreach (var addedPath in addedPaths)
					operationQueue.Enqueue((FILE_ACTION_ADDED, addedPath));

				operationEvent.Set();
			}, App.Logger);
		}

		private void WatchForGitChanges()
		{
			// Enumeration is fire-and-forget; don't set up a watcher on a disposed view model.
			if (isDisposed)
				return;

			var hWatchDir = Win32PInvoke.CreateFileFromApp(
				GitDirectory!,
				1,
				1 | 2 | 4,
				IntPtr.Zero,
				3,
				(uint)Win32PInvoke.File_Attributes.BackupSemantics | (uint)Win32PInvoke.File_Attributes.Overlapped,
				IntPtr.Zero);

			if (hWatchDir.ToInt64() == -1)
				return;

			gitProcessQueueAction ??= Task.Run(() => ProcessGitChangesQueueAsync(watcherCTS.Token));

			var gitWatcherAction = Windows.System.Threading.ThreadPool.RunAsync((x) =>
			{
				var buff = new byte[4096];
				var rand = Guid.NewGuid();
				var notifyFilters = FILE_NOTIFY_CHANGE_DIR_NAME | FILE_NOTIFY_CHANGE_FILE_NAME | FILE_NOTIFY_CHANGE_LAST_WRITE | FILE_NOTIFY_CHANGE_SIZE | FILE_NOTIFY_CHANGE_CREATION;

				var overlapped = new NativeOverlapped();
				using var eventHandle = PInvoke.CreateEvent(null, false, false, null);
				overlapped.EventHandle = eventHandle.DangerousGetHandle();
				const uint INFINITE = 0xFFFFFFFF;

				while (x.Status != AsyncStatus.Canceled)
				{
					unsafe
					{
						fixed (byte* pBuff = buff)
						{
							ref var notifyInformation = ref Unsafe.As<byte, FILE_NOTIFY_INFORMATION>(ref buff[0]);
							if (x.Status == AsyncStatus.Canceled)
								break;

							PInvoke.ReadDirectoryChanges(
								new Windows.Win32.Foundation.HANDLE(hWatchDir),
								pBuff,
								4096,
								true,
								(Windows.Win32.Storage.FileSystem.FILE_NOTIFY_CHANGE)notifyFilters,
								null,
								&overlapped,
								null);

							if (x.Status == AsyncStatus.Canceled)
								break;

							var rc = WaitForSingleObjectEx(overlapped.EventHandle, INFINITE, true);

							uint offset = 0;
							ref var notifyInfo = ref Unsafe.As<byte, FILE_NOTIFY_INFORMATION>(ref buff[offset]);
							if (x.Status == AsyncStatus.Canceled)
								break;

							do
							{
								notifyInfo = ref Unsafe.As<byte, FILE_NOTIFY_INFORMATION>(ref buff[offset]);

								uint action = notifyInfo.Action;

								gitChangesQueue.Enqueue(action);

								offset += notifyInfo.NextEntryOffset;
							}
							while (notifyInfo.NextEntryOffset != 0 && x.Status != AsyncStatus.Canceled);

							gitChangedEvent.Set();
						}
					}
				}

				gitChangesQueue.Clear();
			});

			watcherCTS.Token.Register(() =>
			{
				if (gitWatcherAction is not null)
				{
					gitWatcherAction?.Cancel();

					// Prevent duplicate execution of this block
					gitWatcherAction = null;
				}

				CancelIoEx(hWatchDir, IntPtr.Zero);
				CloseHandle(hWatchDir);
			});
		}

		private async Task ProcessGitChangesQueueAsync(CancellationToken cancellationToken)
		{
			const int DELAY = 200;
			var sampler = new IntervalSampler(100);
			int changes = 0;

			try
			{
				while (!cancellationToken.IsCancellationRequested)
				{
					if (await gitChangedEvent.WaitAsync(DELAY, cancellationToken))
					{
						gitChangedEvent.Reset();
						while (gitChangesQueue.TryDequeue(out var _))
							++changes;

						if (changes != 0 && sampler.CheckNow())
						{
							InvalidateGitStatusSnapshot();
							MarkCurrentDirectorySnapshotDirty(WorkingDirectory);
							await dispatcherQueue.EnqueueOrInvokeAsync(() => GitDirectoryUpdated?.Invoke(null, null!));
							changes = 0;
						}
					}
				}
			}
			catch { }
		}

		private async Task ProcessOperationQueueAsync(CancellationToken cancellationToken, bool hasSyncStatus)
		{
			const uint FILE_ACTION_ADDED = 0x00000001;
			const uint FILE_ACTION_REMOVED = 0x00000002;
			const uint FILE_ACTION_MODIFIED = 0x00000003;
			const uint FILE_ACTION_RENAMED_OLD_NAME = 0x00000004;
			const uint FILE_ACTION_RENAMED_NEW_NAME = 0x00000005;
			const uint FILE_ACTION_ADDED_STREAM = 0x00000006;
			const uint FILE_ACTION_REMOVED_STREAM = 0x00000007;
			const uint FILE_ACTION_MODIFIED_STREAM = 0x00000008;

			// Not a system action, requeued by the stream cases below
			const uint FILE_ACTION_RECHECK_STREAM = 0xFFFFFFFF;

			const int UPDATE_BATCH_SIZE = 32;
			var sampler = new IntervalSampler(200);
			var updateQueue = new Queue<string>();

			var anyEdits = false;
			ListedItem? lastItemAdded = null;
			var rand = Guid.NewGuid();

			// Call when any edits have occurred
			async Task HandleChangesOccurredAsync()
			{
				if (IsValidGitDirectory)
					InvalidateGitStatusSnapshot();

				await OrderFilesAndFoldersAsync();
				await ApplyFilesAndFoldersChangesAsync();

				if (lastItemAdded is not null)
				{
					await RequestSelectionAsync([lastItemAdded]);
					lastItemAdded = null;
				}

				anyEdits = false;
			}

			try
			{
				while (!cancellationToken.IsCancellationRequested)
				{
					if (await operationEvent.WaitAsync(200, cancellationToken))
					{
						operationEvent.Reset();

						while (operationQueue.TryDequeue(out var operation))
						{
							if (cancellationToken.IsCancellationRequested)
								break;

							try
							{
								switch (operation.Action)
								{
									case FILE_ACTION_ADDED:
									case FILE_ACTION_RENAMED_NEW_NAME:
										lastItemAdded = await AddFileOrFolderAsync(operation.FileName);
										if (lastItemAdded is not null)
											anyEdits = true;
										break;

									case FILE_ACTION_MODIFIED:
										if (!updateQueue.Contains(operation.FileName))
											updateQueue.Enqueue(operation.FileName);
										break;

									case FILE_ACTION_REMOVED:
										var itemRemoved = await RemoveFileOrFolderAsync(operation.FileName);
										if (itemRemoved is not null)
											anyEdits = true;
										break;

									case FILE_ACTION_RENAMED_OLD_NAME:
										// Pair OLD_NAME with the following NEW_NAME so the item can be updated
										// in place and stay at its current position instead of jumping to a new
										// sorted slot after a rename (issue #4214). Leaving anyEdits false skips
										// OrderFilesAndFoldersAsync; PropertyChanged keeps the visible name in sync.
										if (operationQueue.TryPeek(out var nextOp) && nextOp.Action == FILE_ACTION_RENAMED_NEW_NAME &&
											filesAndFolders.ToList().FirstOrDefault(x => x.GetRequiredPath().Equals(operation.FileName, StringComparison.OrdinalIgnoreCase)) is { } renamed)
										{
											operationQueue.TryDequeue(out _);
											var newPath = nextOp.FileName;
											var oldPath = operation.FileName;
											var newExtension = Path.GetExtension(newPath);
											var isFile = renamed.PrimaryItemAttribute == StorageItemTypes.File || renamed.IsArchive;
											var isExtensionChanged = isFile && !newExtension.Equals(Path.GetExtension(oldPath), StringComparison.OrdinalIgnoreCase);
											var newTypeName = isExtensionChanged ? FileTypesHelper.GetLocalizedTypeName(newExtension) : null;

											await dispatcherQueue.EnqueueOrInvokeAsync(() =>
											{
												renamed.ItemPath = newPath;
												renamed.ItemNameRaw = Path.GetFileName(newPath);
												renamed.ItemFile = null;
												if (isFile)
													renamed.FileExtension = newExtension;

												if (isExtensionChanged)
													renamed.ItemType = string.IsNullOrEmpty(newTypeName) ? $"{newExtension.Trim('.')} {Strings.File.GetLocalizedResource()}".Trim() : newTypeName;

												foreach (var adsItem in filesAndFolders.OfType<AlternateStreamItem>().Where(x => x.MainStreamPath.Equals(oldPath, StringComparison.OrdinalIgnoreCase)))
													adsItem.ItemPath = $"{newPath}:{adsItem.ItemNameRaw}";
											});

											// The icon, size and extended properties depend on the extension
											if (isExtensionChanged)
											{
												updateQueue.Enqueue(newPath);
												_ = LoadExtendedItemPropertiesAsync(renamed);
											}
										}
										else
										{
											var itemRenamedOld = await RemoveFileOrFolderAsync(operation.FileName);
											if (itemRenamedOld is not null)
												anyEdits = true;
										}
										break;

									case FILE_ACTION_ADDED_STREAM:
									case FILE_ACTION_REMOVED_STREAM:
									case FILE_ACTION_MODIFIED_STREAM:
									case FILE_ACTION_RECHECK_STREAM:
										{
											if (await SyncAlternateStreamsAsync(operation.FileName))
											{
												anyEdits = true;
											}
											else if (operation.Action != FILE_ACTION_RECHECK_STREAM)
											{
												// The notification can arrive before the change is visible on disk
												var streamPath = operation.FileName;
												_ = Task.Delay(500, cancellationToken).ContinueWith(_ =>
												{
													operationQueue.Enqueue((FILE_ACTION_RECHECK_STREAM, streamPath));
													operationEvent.Set();
												}, TaskContinuationOptions.OnlyOnRanToCompletion);
											}

											break;
										}
								}
							}
							catch (Exception ex)
							{
								App.Logger.LogWarning(ex, ex.Message);
							}

							if (anyEdits && sampler.CheckNow())
								await HandleChangesOccurredAsync();
						}

						var itemsToUpdate = new List<string>();
						for (var i = 0; i < UPDATE_BATCH_SIZE && updateQueue.Count > 0; i++)
							itemsToUpdate.Add(updateQueue.Dequeue());

						if (itemsToUpdate.Count > 0 && IsValidGitDirectory)
							InvalidateGitStatusSnapshot();

						await UpdateFilesOrFoldersAsync(itemsToUpdate, hasSyncStatus);
					}

					if (updateQueue.Count > 0)
					{
						var itemsToUpdate = new List<string>();
						for (var i = 0; i < UPDATE_BATCH_SIZE && updateQueue.Count > 0; i++)
							itemsToUpdate.Add(updateQueue.Dequeue());

						if (itemsToUpdate.Count > 0 && IsValidGitDirectory)
							InvalidateGitStatusSnapshot();

						await UpdateFilesOrFoldersAsync(itemsToUpdate, hasSyncStatus);
					}

					if (anyEdits && sampler.CheckNow())
						await HandleChangesOccurredAsync();
				}
			}
			catch
			{
				// Prevent disposed cancellation token
			}

			Debug.WriteLine("aProcessQueueAction done: {0}", rand);
		}

		public Task<ListedItem?> AddFileOrFolderFromShellFile(ShellFileItem item)
		{
			return
				item.IsFolder ?
				UniversalStorageEnumerator.AddFolderAsync(ShellStorageFolder.FromShellItem(item), currentStorageFolder, addFilesCTS.Token) :
				UniversalStorageEnumerator.AddFileAsync(ShellStorageFile.FromShellItem(item), currentStorageFolder, addFilesCTS.Token);
		}

		private async Task AddFileOrFolderAsync(ListedItem? item)
		{
			if (item is null)
				return;

			try
			{
				await enumFolderSemaphore.WaitAsync(semaphoreCTS.Token);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			if (!filesAndFolders.ToList().Any(x => x.GetRequiredPath().Equals(item.GetRequiredPath(), StringComparison.OrdinalIgnoreCase))) // Avoid adding duplicate items
			{
				filesAndFolders.Add(item);

				if (UserSettingsService.FoldersSettingsService.AreAlternateStreamsVisible)
				{
					// New file added, enumerate ADS
					foreach (var ads in Win32Helper.GetAlternateStreams(item.GetRequiredPath()))
					{
						var adsItem = Win32StorageEnumerator.GetAlternateStream(ads, item);
						filesAndFolders.Add(adsItem);
					}
				}
			}

			enumFolderSemaphore.Release();
		}

		private async Task<ListedItem?> AddFileOrFolderAsync(string fileOrFolderPath)
		{
			FINDEX_INFO_LEVELS findInfoLevel = FINDEX_INFO_LEVELS.FindExInfoBasic;
			var additionalFlags = FIND_FIRST_EX_CASE_SENSITIVE;

			IntPtr hFile = FindFirstFileExFromApp(fileOrFolderPath, findInfoLevel, out WIN32_FIND_DATA findData, FINDEX_SEARCH_OPS.FindExSearchNameMatch, IntPtr.Zero,
												  additionalFlags);
			if (hFile.ToInt64() == -1)
			{
				// If we cannot find the file (probably since it doesn't exist anymore) simply exit without adding it
				return null;
			}

			FindClose(hFile);

			var isSystem = ((FileAttributes)findData.dwFileAttributes & FileAttributes.System) == FileAttributes.System;
			var isHidden = ((FileAttributes)findData.dwFileAttributes & FileAttributes.Hidden) == FileAttributes.Hidden;
			var startWithDot = findData.cFileName.StartsWith('.');
			if ((isHidden &&
			   (!UserSettingsService.FoldersSettingsService.ShowHiddenItems ||
			   (isSystem && !UserSettingsService.FoldersSettingsService.ShowProtectedSystemFiles))) ||
			   (startWithDot && !UserSettingsService.FoldersSettingsService.ShowDotFiles))
			{
				// Do not add to file list if hidden/system attribute is set and system/hidden file are not to be shown
				return null;
			}

			var parentPath = Directory.GetParent(fileOrFolderPath)?.FullName
				?? throw new InvalidOperationException("The added item does not have a parent directory.");

			ListedItem? listedItem;

			// FILE_ATTRIBUTE_DIRECTORY
			if ((findData.dwFileAttributes & 0x10) > 0)
				listedItem = await Win32StorageEnumerator.GetFolder(findData, parentPath, IsValidGitDirectory, addFilesCTS.Token);
			else
				listedItem = await Win32StorageEnumerator.GetFile(findData, parentPath, IsValidGitDirectory, addFilesCTS.Token);

			if (listedItem is null)
				return null;

			if ((findData.dwFileAttributes & Win32StorageEnumerator.CloudOrReparseAttributeMask) != 0 &&
				!string.IsNullOrEmpty(listedItem.ItemPath))
			{
				(win32SpecialAttributePaths ??= new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase))
					.TryAdd(listedItem.ItemPath, 0);
			}

			await AddFileOrFolderAsync(listedItem);

			return listedItem;
		}

		private async Task<(ListedItem Item, CloudDriveSyncStatus? SyncStatus, long? Size, DateTimeOffset Created, DateTimeOffset Modified)?> GetFileOrFolderUpdateInfoAsync(ListedItem item, bool hasSyncStatus)
		{
			IStorageItem? storageItem = null;
			if (item.PrimaryItemAttribute == StorageItemTypes.File)
				storageItem = (await GetFileFromPathAsync(item.GetRequiredPath())).Result;
			else if (item.PrimaryItemAttribute == StorageItemTypes.Folder)
				storageItem = (await GetFolderFromPathAsync(item.GetRequiredPath())).Result;

			if (storageItem is not null)
			{
				CloudDriveSyncStatus? syncStatus = hasSyncStatus ? await CheckCloudDriveSyncStatusAsync(storageItem) : null;
				long? size = null;
				DateTimeOffset created = default, modified = default;

				if (storageItem.IsOfType(StorageItemTypes.File))
				{
					var file = storageItem.AsBaseStorageFile()
						?? throw new InvalidOperationException("The storage item reported a file type but is not a storage file.");

					var properties = await file.GetBasicPropertiesAsync();
					size = (long)properties.Size;
					modified = properties.DateModified;
					created = properties.DateCreated;
				}
				else if (storageItem.IsOfType(StorageItemTypes.Folder))
				{
					var folder = storageItem.AsBaseStorageFolder()
						?? throw new InvalidOperationException("The storage item reported a folder type but is not a storage folder.");

					var properties = await folder.GetBasicPropertiesAsync();
					size = item.IsArchive ? (long)properties.Size : null;
					modified = properties.DateModified;
					created = properties.DateCreated;
				}

				return (item, syncStatus, size, created, modified);
			}

			return null;
		}

		private async Task UpdateFilesOrFoldersAsync(IEnumerable<string> paths, bool hasSyncStatus)
		{
			foreach (var path in paths)
			{
				var item = filesAndFolders.ToList().FirstOrDefault(x => x.GetRequiredPath().Equals(path, StringComparison.OrdinalIgnoreCase));
				if (item is not null && item.NeedsDelayedThumbnailLoad)
				{
					App.Logger.LogInformation("FILE_ACTION_MODIFIED thumbnail retry triggered [{Id}] '{Extension}'.", path.GetHashCode(), Path.GetExtension(path));

					// Removing the entry takes ownership; a concurrent continuation that lost the
					// race sees its entry gone and backs off without touching the disposed source
					if (thumbnailRetryDebounce.TryRemove(path, out var existingCts))
					{
						existingCts.Cancel();
						existingCts.Dispose();
					}

					var debounceCts = new CancellationTokenSource();
					var debounceToken = debounceCts.Token;
					thumbnailRetryDebounce[path] = debounceCts;

					_ = Task.Delay(500, debounceToken)
						.ContinueWith(_ =>
						{
							if (!thumbnailRetryDebounce.TryRemove(new KeyValuePair<string, CancellationTokenSource>(path, debounceCts)))
								return Task.CompletedTask;

							debounceCts.Dispose();

							item.NeedsDelayedThumbnailLoad = false;
							return LoadThumbnailAsync(item, debounceToken);
						}, debounceToken, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default)
						.Unwrap();
				}
			}

			try
			{
				await enumFolderSemaphore.WaitAsync(semaphoreCTS.Token);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			try
			{
				var matchingItems = filesAndFolders.ToList().Where(x => paths.Any(p => p.Equals(x.ItemPath, StringComparison.OrdinalIgnoreCase))).ToList();
				var results = await Task.WhenAll(matchingItems.Select(x => GetFileOrFolderUpdateInfoAsync(x, hasSyncStatus)));
				await Task.WhenAll(matchingItems.Select(ShellPropertyValueLoader.ReloadAsync));

				await dispatcherQueue.EnqueueOrInvokeAsync(() =>
				{
					var itemsRegrouped = false;

					foreach (var result in results)
					{
						if (result is not null)
						{
							var item = result.Value.Item;
							item.ItemDateModifiedReal = result.Value.Modified;
							item.ItemDateCreatedReal = result.Value.Created;

							if (result.Value.SyncStatus is not null)
								item.SyncStatusUI = CloudDriveSyncStatusUI.FromCloudDriveSyncStatus(result.Value.SyncStatus.Value);

							if (result.Value.Size is not null)
							{
								item.FileSizeBytes = result.Value.Size.Value;
								item.FileSize = item.FileSizeBytes.ToSizeString();
							}

							// Move the item to its correct group when the updated properties change
							// its group key, e.g. when the date modified is restored after
							// extracting an archive, see #14461
							itemsRegrouped |= FilesAndFolders.UpdateItemGroup(item);
						}
					}

					// Sort the changed groups and their position among the other groups
					if (itemsRegrouped)
					{
						// Suppress the multi-item Replace notifications raised while sorting,
						// which the XAML list controls cannot process, and fire a single Reset
						FilesAndFolders.BeginBulkOperation();
						try
						{
							OrderGroups();
						}
						finally
						{
							FilesAndFolders.EndBulkOperation();
						}
					}
				},
				Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
			}
			finally
			{
				enumFolderSemaphore.Release();
			}
		}

		public async Task<ListedItem?> RemoveFileOrFolderAsync(string path)
		{
			try
			{
				await enumFolderSemaphore.WaitAsync(semaphoreCTS.Token);
			}
			catch (OperationCanceledException)
			{
				return null;
			}

			try
			{
				var matchingItem = filesAndFolders.ToList().FirstOrDefault(x => x.GetRequiredPath().Equals(path, StringComparison.OrdinalIgnoreCase));

				if (matchingItem is not null)
				{
					filesAndFolders.Remove(matchingItem);

					if (thumbnailRetryDebounce.TryRemove(matchingItem.GetRequiredPath(), out var debounceCts))
					{
						debounceCts.Cancel();
						debounceCts.Dispose();
					}

					if (UserSettingsService.FoldersSettingsService.AreAlternateStreamsVisible)
					{
						// Main file is removed, remove connected ADS
						foreach (var adsItem in filesAndFolders.ToArray().Where(x => x is AlternateStreamItem ads && ads.MainStreamPath.Equals(matchingItem.ItemPath, StringComparison.OrdinalIgnoreCase)))
							filesAndFolders.Remove(adsItem);
					}

					return matchingItem;
				}
			}
			finally
			{
				enumFolderSemaphore.Release();
			}

			return null;
		}

		public async Task RefreshAlternateStreamsAsync(string streamPath)
		{
			if (await SyncAlternateStreamsAsync(streamPath))
			{
				await OrderFilesAndFoldersAsync();
				await ApplyFilesAndFoldersChangesAsync();
			}
		}

		private Task<bool> SyncAlternateStreamsAsync(string streamPath)
		{
			// Streams are named "<file>:<stream>", a colon before the last separator is the drive colon
			var separatorIndex = streamPath.LastIndexOf(':');
			if (separatorIndex <= streamPath.LastIndexOf('\\'))
				return Task.FromResult(false);

			return SyncAlternateStreamsForFileAsync(streamPath.Substring(0, separatorIndex));
		}

		private async Task<bool> SyncAlternateStreamsForFileAsync(string mainStreamPath)
		{
			if (!UserSettingsService.FoldersSettingsService.AreAlternateStreamsVisible)
				return false;

			try
			{
				await enumFolderSemaphore.WaitAsync(semaphoreCTS.Token);
			}
			catch (OperationCanceledException)
			{
				return false;
			}

			try
			{
				var items = filesAndFolders.ToArray();
				var mainItem = items.FirstOrDefault(x => x is not AlternateStreamItem && x.GetRequiredPath().Equals(mainStreamPath, StringComparison.OrdinalIgnoreCase));
				if (mainItem is null)
					return false;

				// Opening a stream raises more stream notifications, so only enumerate them
				var onDisk = Win32Helper.GetAlternateStreams(mainStreamPath)
					.Select(ads => Win32StorageEnumerator.GetAlternateStream(ads, mainItem))
					.ToDictionary(x => x.GetRequiredPath(), StringComparer.OrdinalIgnoreCase);

				var anyChanges = false;
				var resizedItems = new List<(ListedItem Item, ListedItem Current)>();

				foreach (var adsItem in items.OfType<AlternateStreamItem>().Where(x => x.MainStreamPath.Equals(mainStreamPath, StringComparison.OrdinalIgnoreCase)))
				{
					if (!onDisk.Remove(adsItem.GetRequiredPath(), out var current))
					{
						filesAndFolders.Remove(adsItem);
						anyChanges = true;
					}
					else if (current.FileSizeBytes != adsItem.FileSizeBytes)
					{
						resizedItems.Add((adsItem, current));
					}
				}

				foreach (var adsItem in onDisk.Values)
				{
					filesAndFolders.Add(adsItem);
					anyChanges = true;
				}

				if (resizedItems.Count > 0)
				{
					await dispatcherQueue.EnqueueOrInvokeAsync(() =>
					{
						foreach (var (item, current) in resizedItems)
						{
							item.FileSizeBytes = current.FileSizeBytes;
							item.FileSize = current.FileSize;
						}
					});
				}

				return anyChanges;
			}
			finally
			{
				enumFolderSemaphore.Release();
			}
		}

		public async Task AddSearchResultsToCollectionAsync(ObservableCollection<ListedItem> searchItems, string currentSearchPath)
		{
			filesAndFolders.Clear();
			filesAndFolders.AddRange(searchItems);

			await OrderFilesAndFoldersAsync();
			await ApplyFilesAndFoldersChangesAsync();
		}

		public async Task SearchAsync(FolderSearch search)
		{
			CancelSearch();
			var loadGeneration = ++activeLoadGeneration;
			var currentSearchCTS = searchCTS = new CancellationTokenSource();
			var token = currentSearchCTS.Token;
			loadedDirectoryPath = null;
			currentDirectorySnapshotDirty = false;
			currentDirectorySnapshotSaved = false;
			filesAndFolders.Clear();
			isCurrentDirectoryWin32Enumerated = false;
			InvalidateGitStatusSnapshot();
			directoryKnownTaggedPaths = new Lazy<ConcurrentDictionary<string, ulong?>>(
				() => LoadKnownTaggedPaths(WorkingDirectory),
				LazyThreadSafetyMode.ExecutionAndPublication);
			IsLoadingItems = true;
			ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Starting });
			IsSearchResults = true;
			HasNoWatcher = true;
			try
			{
				await ApplyFilesAndFoldersChangesAsync();
				EmptyTextType = EmptyTextType.None;

				SearchHeaderTitle = !string.IsNullOrEmpty(search.Query)
					? string.Format(Strings.SearchResultsFor.GetLocalizedResource(), search.Query)
					: string.Empty;

				if (SearchIconBitmapImage is null)
					SearchIconBitmapImage ??= await UIHelpers.GetSearchIconResource();

				ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.InProgress });

				if (UserSettingsService.GeneralSettingsService.EnableNaturalLanguageSearch &&
					search.Query is { } query && await NaturalLanguageSearch.TryTranslateToAqsAsync(query, token) is { } aqs)
					search.Query = $"${aqs}";

				// Stops late ticks from appending after the final apply
				using var tickCTS = CancellationTokenSource.CreateLinkedTokenSource(token);
				var tickToken = tickCTS.Token;
				void Search_SearchTick(object? sender, IReadOnlyList<ListedItem> newItems) => _ = AppendSearchResultsAsync(newItems, tickToken);

				var results = new List<ListedItem>();
				search.DispatcherQueue = dispatcherQueue;
				search.SearchTick += Search_SearchTick;
				try
				{
					await search.SearchAsync(results, token);
				}
				finally
				{
					search.SearchTick -= Search_SearchTick;
					tickCTS.Cancel();
				}

				if (!token.IsCancellationRequested)
				{
					await PreloadIconsAsync(results);
					filesAndFolders = new ConcurrentCollection<ListedItem>(results);

					await OrderFilesAndFoldersAsync();
					await ApplyFilesAndFoldersChangesAsync();
				}
			}
			finally
			{
				// A newer search or folder load owns the loading state
				if (ReferenceEquals(searchCTS, currentSearchCTS) && loadGeneration == activeLoadGeneration)
				{
					IsLoadingItems = false;
					ItemLoadStatusChanged?.Invoke(this, new ItemLoadStatusChangedEventArgs() { Status = ItemLoadStatusChangedEventArgs.ItemLoadStatus.Complete });
				}
			}
		}

		private async Task AppendSearchResultsAsync(IReadOnlyList<ListedItem> newItems, CancellationToken token)
		{
			try
			{
				await bulkOperationSemaphore.WaitAsync(token);
			}
			catch (OperationCanceledException)
			{
				return;
			}

			try
			{
				await PreloadIconsAsync(newItems);
				await dispatcherQueue.EnqueueOrInvokeAsync(() =>
				{
					if (token.IsCancellationRequested)
						return;

					filesAndFolders.AddRange(newItems);
					foreach (var item in newItems)
						pendingSearchResults.Enqueue(item);

					var filter = FilesAndFoldersFilter;
					var appendedCount = 0;
					while (appendedCount < MaxSearchResultsAppendedPerTick && pendingSearchResults.TryDequeue(out var item))
					{
						if (!MatchesFilter(item, filter))
							continue;

						FilesAndFolders.Add(item);
						appendedCount++;
					}

					UpdateEmptyTextType();
					DirectoryInfoUpdated?.Invoke(this, EventArgs.Empty);
				});
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, ex.Message);
			}
			finally
			{
				bulkOperationSemaphore.Release();
			}
		}

		private async Task PreloadIconsAsync(IEnumerable<ListedItem> items)
		{
			var iconSize = GetPreloadIconSize();
			foreach (var item in items)
				item.PreloadedIconData ??= await iconCacheService.GetIconAsync(item.ItemPath, item.IsFolder ? null : item.FileExtension, item.IsFolder, iconSize);
		}

		public void CancelSearch()
		{
			searchCTS?.Cancel();
		}

		public void Dispose()
		{
			if (isDisposed)
				return;

			isDisposed = true;
			ClearDirectorySnapshotCache();
			ResetWorkingRootState(rootPath: null, sourcePath: null, resolved: true);
			CancelLoadAndClearFiles();
			StopWatchingForLocationRestoration();
			filterDebounceCS?.Cancel();
			networkAvailabilityCTS?.Dispose();
			semaphoreCTS.Cancel();
			searchCTS?.Cancel();
			updateTagGroupCTS?.Cancel();
			App.Logger.LogInformation($"ShellViewModel.Dispose: CurrentFolder={LogPathHelper.RedactPath(CurrentFolder?.ItemPath)}");

			StorageTrashBinService.Watcher.ItemAdded -= RecycleBinItemCreatedAsync;
			StorageTrashBinService.Watcher.ItemDeleted -= RecycleBinItemDeletedAsync;
			StorageTrashBinService.Watcher.RefreshRequested -= RecycleBinRefreshRequestedAsync;
			UserSettingsService.OnSettingChangedEvent -= UserSettingsService_OnSettingChangedEvent;
			fileTagsSettingsService.OnSettingImportedEvent -= FileTagsSettingsService_OnSettingUpdated;
			fileTagsSettingsService.OnTagsUpdated -= FileTagsSettingsService_OnSettingUpdated;
			folderSizeProvider.SizeChanged -= FolderSizeProvider_SizeChanged;
			folderSettings.LayoutModeChangeRequested -= LayoutModeChangeRequested;

			addFilesCTS.Cancel();
			loadPropsCTS.Cancel();
			loadPropsCTS.Dispose();

			// Cancel but don't dispose: fire-and-forget watcher setup may still read watcherCTS.Token,
			// which throws once disposed. Cancel() still fires the handle-releasing callbacks.
			watcherCTS.Cancel();
			SearchIconBitmapImage = null;
			currentStorageFolder = null;
		}
	}

	public sealed class PageTypeUpdatedEventArgs
	{
		public bool IsTypeCloudDrive { get; set; }

		public bool IsTypeRecycleBin { get; set; }

		public bool IsTypeGitRepository { get; set; }

		public bool IsTypeSearchResults { get; set; }
	}

	public sealed class WorkingDirectoryModifiedEventArgs : EventArgs
	{
		public string? Path { get; set; }

		public string? Name { get; set; }

		public bool IsLibrary { get; set; }
	}

	public sealed class ItemLoadStatusChangedEventArgs : EventArgs
	{
		public enum ItemLoadStatus
		{
			Starting,
			InProgress,
			Complete
		}

		public ItemLoadStatus Status { get; set; }

		/// <summary>
		/// This property may not be provided consistently if Status is not Complete
		/// </summary>
		public string? PreviousDirectory { get; set; }

		/// <summary>
		/// This property may not be provided consistently if Status is not Complete
		/// </summary>
		public string? Path { get; set; }
	}

	public enum GitProperties
	{
		None,
		Status,
		Commit,
		All,
	}
}
