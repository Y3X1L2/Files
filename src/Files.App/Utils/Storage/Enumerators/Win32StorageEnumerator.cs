// Copyright (c) Files Community
// Licensed under the MIT License.

using Files.App.Services.SizeProvider;
using Files.Shared.Helpers;
using System.IO;
using Windows.Storage;
using FileAttributes = System.IO.FileAttributes;

namespace Files.App.Utils.Storage
{
	public static class Win32StorageEnumerator
	{
		internal const uint CloudOrReparseAttributeMask =
			(uint)FileAttributes.ReparsePoint |
			(uint)FileAttributes.Offline |
			0x00040000u | // FILE_ATTRIBUTE_RECALL_ON_OPEN
			0x00080000u | // FILE_ATTRIBUTE_PINNED
			0x00100000u | // FILE_ATTRIBUTE_UNPINNED
			0x00400000u;  // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS

		private static readonly ISizeProvider folderSizeProvider = Ioc.Default.GetRequiredService<ISizeProvider>();
		private static readonly IStorageCacheService fileListCache = Ioc.Default.GetRequiredService<IStorageCacheService>();

		private static readonly string folderTypeTextLocalized = Strings.Folder.GetLocalizedResource();

		private static readonly string fileTypeTextLocalized = Strings.File.GetLocalizedResource();

		public static async Task<List<ListedItem>> ListEntries(
			string path,
			Win32PInvoke.SafeFindHandle hFile,
			Win32PInvoke.WIN32_FIND_DATA findData,
			CancellationToken cancellationToken,
			int countLimit,
			bool? isGitRepository,
			Func<List<ListedItem>, Task> intermediateAction,
			Action<string>? onSpecialAttributePath = null
		)
		{
			var sampler = new IntervalSampler(500);
			const int firstBatchSize = 1024;
			var firstBatchSampler = new IntervalSampler(16);
			var hasFlushedFirstBatch = false;
			var tempList = new List<ListedItem>();
			var count = 0;

			IUserSettingsService userSettingsService = Ioc.Default.GetRequiredService<IUserSettingsService>();
			bool CalculateFolderSizes = userSettingsService.FoldersSettingsService.CalculateFolderSizes;
			bool showHiddenItems = userSettingsService.FoldersSettingsService.ShowHiddenItems;
			bool showProtectedSystemFiles = userSettingsService.FoldersSettingsService.ShowProtectedSystemFiles;
			bool showDotFiles = userSettingsService.FoldersSettingsService.ShowDotFiles;
			bool areAlternateStreamsVisible = userSettingsService.FoldersSettingsService.AreAlternateStreamsVisible;

			var isGitRepo = isGitRepository ?? (GitHelpers.IsRepositoryEx(path, out var repoPath) &&
				!string.IsNullOrEmpty(await GitHelpers.GetRepositoryHeadName(repoPath)));
			var rawHandle = hFile.DangerousGetHandle();

			try
			{
				do
				{
					var attrs = (FileAttributes)findData.dwFileAttributes;
					var isSystem = (attrs & FileAttributes.System) == FileAttributes.System;
					var isHidden = (attrs & FileAttributes.Hidden) == FileAttributes.Hidden;
					var startWithDot = findData.cFileName.StartsWith('.');
					if ((!isHidden ||
						(showHiddenItems &&
							(!isSystem || showProtectedSystemFiles))) &&
						(!startWithDot || showDotFiles))
					{
						if ((attrs & FileAttributes.Directory) != FileAttributes.Directory)
						{
							var file = await GetFileCore(findData, path, isGitRepo, cancellationToken);
							if (file is not null)
							{
								var filePath = file.ItemPath!;
								if ((findData.dwFileAttributes & CloudOrReparseAttributeMask) != 0)
									onSpecialAttributePath?.Invoke(filePath);

								tempList.Add(file);
								++count;

								if (areAlternateStreamsVisible)
									tempList.AddRange(EnumAdsForPath(filePath, file));
							}
						}
						else
						{
							if (findData.cFileName != "." && findData.cFileName != "..")
							{
								var folder = await GetFolderCore(findData, path, isGitRepo, cancellationToken);
								if (folder is not null)
								{
									var folderPath = folder.ItemPath!;
									if ((findData.dwFileAttributes & CloudOrReparseAttributeMask) != 0)
										onSpecialAttributePath?.Invoke(folderPath);

									tempList.Add(folder);
									++count;

									if (areAlternateStreamsVisible)
										tempList.AddRange(EnumAdsForPath(folderPath, folder));

									if (CalculateFolderSizes)
									{
										if (folderSizeProvider.TryGetSize(folderPath, out var size))
										{
											folder.FileSizeBytes = (long)size;
											folder.FileSize = size.ToSizeString();
										}

										_ = folderSizeProvider.UpdateAsync(folderPath, cancellationToken);
									}
								}
							}
						}
					}

					if (cancellationToken.IsCancellationRequested || count == countLimit)
						break;

					if (intermediateAction is not null && tempList.Count > 0 &&
						(hasFlushedFirstBatch
							? sampler.CheckNow()
							: tempList.Count >= firstBatchSize || firstBatchSampler.CheckNow()))
					{
						hasFlushedFirstBatch = true;
						await intermediateAction(tempList);
						sampler.Reset();

						// clear the temporary list every time we do an intermediate action
						tempList.Clear();
					}
				} while (Win32PInvoke.FindNextFile(rawHandle, out findData));
			}
			finally
			{
				hFile.Dispose();
			}

			return tempList;
		}

		private static IEnumerable<ListedItem> EnumAdsForPath(string itemPath, ListedItem main)
		{
			foreach (var ads in Win32Helper.GetAlternateStreams(itemPath))
				yield return GetAlternateStream(ads, main);
		}

		public static ListedItem GetAlternateStream((string Name, long Size) ads, ListedItem main)
		{
			string itemType = Strings.File.GetLocalizedResource();
			string? itemFileExtension = null;

			if (ads.Name.Contains('.'))
			{
				itemFileExtension = Path.GetExtension(ads.Name);
				itemType = itemFileExtension!.Trim('.') + " " + itemType;
			}

			string adsName = ads.Name.Substring(1, ads.Name.Length - 7); // Remove ":" and ":$DATA"

			return new AlternateStreamItem()
			{
				PrimaryItemAttribute = StorageItemTypes.File,
				FileExtension = itemFileExtension,
				FileImage = null,
				LoadFileIcon = false,
				ItemNameRaw = adsName,
				IsHiddenItem = false,
				Opacity = Constants.UI.DimItemOpacity,
				ItemDateModifiedReal = main.ItemDateModifiedReal,
				ItemDateAccessedReal = main.ItemDateAccessedReal,
				ItemDateCreatedReal = main.ItemDateCreatedReal,
				ItemType = itemType,
				ItemPath = $"{main.ItemPath}:{adsName}",
				FileSize = ads.Size.ToSizeString(),
				FileSizeBytes = ads.Size
			};
		}

		public static Task<ListedItem?> GetFolder(
			Win32PInvoke.WIN32_FIND_DATA findData,
			string pathRoot,
			bool isGitRepo,
			CancellationToken cancellationToken
		)
		{
			return GetFolderCore(findData, pathRoot, isGitRepo, cancellationToken).AsTask();
		}

		private static ValueTask<ListedItem?> GetFolderCore(
			Win32PInvoke.WIN32_FIND_DATA findData,
			string pathRoot,
			bool isGitRepo,
			CancellationToken cancellationToken
		)
		{
			if (cancellationToken.IsCancellationRequested)
				return ValueTask.FromResult<ListedItem?>(null);

			if (!TryFileTimeToDateTimeUtc(findData.ftLastWriteTime, out var itemModifiedDate) ||
				!TryFileTimeToDateTimeUtc(findData.ftCreationTime, out var itemCreatedDate))
			{
				// Invalid date means invalid findData, do not add to list
				return ValueTask.FromResult<ListedItem?>(null);
			}

			var itemPath = Path.Combine(pathRoot, findData.cFileName);
			var displayNameTask = fileListCache.GetDisplayName(itemPath, cancellationToken);
			if (displayNameTask.IsCompletedSuccessfully)
				return ValueTask.FromResult<ListedItem?>(CreateFolderItem(findData, itemPath, displayNameTask.Result, itemModifiedDate, itemCreatedDate, isGitRepo));

			return AwaitAndCreateFolderAsync(displayNameTask, findData, itemPath, itemModifiedDate, itemCreatedDate, isGitRepo);
		}

		private static async ValueTask<ListedItem?> AwaitAndCreateFolderAsync(
			ValueTask<string> displayNameTask,
			Win32PInvoke.WIN32_FIND_DATA findData,
			string itemPath,
			DateTime itemModifiedDate,
			DateTime itemCreatedDate,
			bool isGitRepo)
		{
			var itemName = await displayNameTask;
			return CreateFolderItem(findData, itemPath, itemName, itemModifiedDate, itemCreatedDate, isGitRepo);
		}

		private static ListedItem CreateFolderItem(
			Win32PInvoke.WIN32_FIND_DATA findData,
			string itemPath,
			string itemName,
			DateTime itemModifiedDate,
			DateTime itemCreatedDate,
			bool isGitRepo)
		{
			if (string.IsNullOrEmpty(itemName))
			{
				itemName = findData.cFileName;

				// The shell only reads desktop.ini for folders marked ReadOnly or System, and keeps the raw name for junctions
				const FileAttributes desktopIniFlags = FileAttributes.ReadOnly | FileAttributes.System;
				var attributes = (FileAttributes)findData.dwFileAttributes;
				if ((attributes & desktopIniFlags) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
					itemName = Win32Helper.GetLocalizedName(itemPath) ?? itemName;
			}

			bool isHidden = ((FileAttributes)findData.dwFileAttributes & FileAttributes.Hidden) == FileAttributes.Hidden;
			double opacity = isHidden ? Constants.UI.DimItemOpacity : 1;

			if (isGitRepo)
			{
				return new GitItem()
				{
					PrimaryItemAttribute = StorageItemTypes.Folder,
					ItemNameRaw = itemName,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateCreatedReal = itemCreatedDate,
					ItemType = folderTypeTextLocalized,
					FileImage = null,
					IsHiddenItem = isHidden,
					Opacity = opacity,
					LoadFileIcon = false,
					ItemPath = itemPath,
					FileSize = null,
					FileSizeBytes = 0,
				};
			}
			else
			{
				return new ListedItem(null)
				{
					PrimaryItemAttribute = StorageItemTypes.Folder,
					ItemNameRaw = itemName,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateCreatedReal = itemCreatedDate,
					ItemType = folderTypeTextLocalized,
					FileImage = null,
					IsHiddenItem = isHidden,
					Opacity = opacity,
					LoadFileIcon = false,
					ItemPath = itemPath,
					FileSize = null,
					FileSizeBytes = 0,
				};
			}
		}

		public static Task<ListedItem?> GetFile(
			Win32PInvoke.WIN32_FIND_DATA findData,
			string pathRoot,
			bool isGitRepo,
			CancellationToken cancellationToken
		)
		{
			return GetFileCore(findData, pathRoot, isGitRepo, cancellationToken).AsTask();
		}

		private static ValueTask<ListedItem?> GetFileCore(
			Win32PInvoke.WIN32_FIND_DATA findData,
			string pathRoot,
			bool isGitRepo,
			CancellationToken cancellationToken
		)
		{
			if (cancellationToken.IsCancellationRequested)
				return ValueTask.FromResult<ListedItem?>(null);

			if (!TryFileTimeToDateTimeUtc(findData.ftLastWriteTime, out var itemModifiedDate) ||
				!TryFileTimeToDateTimeUtc(findData.ftCreationTime, out var itemCreatedDate) ||
				!TryFileTimeToDateTimeUtc(findData.ftLastAccessTime, out var itemLastAccessDate))
			{
				// Invalid date means invalid findData, do not add to list
				return ValueTask.FromResult<ListedItem?>(null);
			}

			var itemName = findData.cFileName;
			var itemPath = Path.Combine(pathRoot, itemName);

			long itemSizeBytes = findData.GetSize();
			string itemType = fileTypeTextLocalized;
			var itemFileExtension = itemName.Contains('.') ? Path.GetExtension(itemName) : null;

			if (itemFileExtension is not null)
			{
				// Resolve the localized type here (cached by extension) so it's correct from the first paint and sorts right
				var localizedType = FileTypesHelper.GetLocalizedTypeName(itemFileExtension);
				itemType = !string.IsNullOrEmpty(localizedType)
					? localizedType
					: itemFileExtension.Trim('.') + " " + itemType;
			}

			bool itemThumbnailImgVis = false;
			bool isHidden = ((FileAttributes)findData.dwFileAttributes & FileAttributes.Hidden) == FileAttributes.Hidden;
			double opacity = isHidden ? Constants.UI.DimItemOpacity : 1;

			// https://learn.microsoft.com/openspecs/windows_protocols/ms-fscc/c8e77b37-3909-4fe6-a4ea-2b9d423b1ee4
			bool isReparsePoint = ((FileAttributes)findData.dwFileAttributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
			bool isSymlink = isReparsePoint && findData.dwReserved0 == Win32PInvoke.IO_REPARSE_TAG_SYMLINK;

			if (isSymlink)
			{
				var targetPath = Win32Helper.ParseSymLink(itemPath);
				if (isGitRepo)
				{
					return ValueTask.FromResult<ListedItem?>(new GitShortcutItem()
					{
						PrimaryItemAttribute = StorageItemTypes.File,
						FileExtension = itemFileExtension,
						IsHiddenItem = isHidden,
						Opacity = opacity,
						FileImage = null,
						LoadFileIcon = itemThumbnailImgVis,
						ItemNameRaw = itemName,
						ItemDateModifiedReal = itemModifiedDate,
						ItemDateAccessedReal = itemLastAccessDate,
						ItemDateCreatedReal = itemCreatedDate,
						ItemType = Strings.Shortcut.GetLocalizedResource(),
						ItemPath = itemPath,
						FormatSizeFromBytes = true,
						FileSizeBytes = itemSizeBytes,
						TargetPath = targetPath,
						IsSymLink = true,
					});
				}
				else
				{
					return ValueTask.FromResult<ListedItem?>(new ShortcutItem(null)
					{
						PrimaryItemAttribute = StorageItemTypes.File,
						FileExtension = itemFileExtension,
						IsHiddenItem = isHidden,
						Opacity = opacity,
						FileImage = null,
						LoadFileIcon = itemThumbnailImgVis,
						ItemNameRaw = itemName,
						ItemDateModifiedReal = itemModifiedDate,
						ItemDateAccessedReal = itemLastAccessDate,
						ItemDateCreatedReal = itemCreatedDate,
						ItemType = Strings.Shortcut.GetLocalizedResource(),
						ItemPath = itemPath,
						FormatSizeFromBytes = true,
						FileSizeBytes = itemSizeBytes,
						TargetPath = targetPath,
						IsSymLink = true
					});
				}
			}
			else if (IsShortcutOrUrlExtension(itemFileExtension))
			{
				return CreateShortcutFileAsync(
					itemName,
					itemPath,
					itemFileExtension!,
					isHidden,
					opacity,
					itemModifiedDate,
					itemLastAccessDate,
					itemCreatedDate,
					itemSizeBytes,
					isGitRepo);
			}
			else if (itemFileExtension is not null &&
				itemFileExtension.Equals(ShellLibraryItem.EXTENSION, StringComparison.OrdinalIgnoreCase) &&
				App.LibraryManager.TryGetLibrary(itemPath, out var library))
			{
				return ValueTask.FromResult<ListedItem?>(new LibraryItem(library)
				{
					Opacity = opacity,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateCreatedReal = itemCreatedDate,
				});
			}
			else if (IsBrowsableZipExtension(itemFileExtension) && ZipStorageFolder.IsZipPath(itemPath))
			{
				return CreateZipOrRegularFileAsync(
					itemName,
					itemPath,
					itemFileExtension,
					itemType,
					isHidden,
					opacity,
					itemModifiedDate,
					itemLastAccessDate,
					itemCreatedDate,
					itemSizeBytes,
					isGitRepo);
			}

			return ValueTask.FromResult<ListedItem?>(CreateRegularFileItem(
				itemName,
				itemPath,
				itemFileExtension,
				itemType,
				isHidden,
				opacity,
				itemModifiedDate,
				itemLastAccessDate,
				itemCreatedDate,
				itemSizeBytes,
				isGitRepo));
		}

		private static async ValueTask<ListedItem?> CreateShortcutFileAsync(
			string itemName,
			string itemPath,
			string itemFileExtension,
			bool isHidden,
			double opacity,
			DateTime itemModifiedDate,
			DateTime itemLastAccessDate,
			DateTime itemCreatedDate,
			long itemSizeBytes,
			bool isGitRepo)
		{
			var isUrl = itemFileExtension.Equals(".url", StringComparison.OrdinalIgnoreCase);

			// Listing only needs the data stored in the link file; resolving the target
			// can block on moved or unreachable targets and is done when the item is opened
			var shInfo = await FileOperationsHelpers.ParseLinkAsync(itemPath, resolveTarget: false) ?? new ShellLinkItem { TargetPath = string.Empty };

			if (isGitRepo)
			{
				return new GitShortcutItem()
				{
					PrimaryItemAttribute = shInfo.IsFolder ? StorageItemTypes.Folder : StorageItemTypes.File,
					FileExtension = itemFileExtension,
					IsHiddenItem = isHidden,
					Opacity = opacity,
					FileImage = null,
					LoadFileIcon = false,
					ItemNameRaw = itemName,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateAccessedReal = itemLastAccessDate,
					ItemDateCreatedReal = itemCreatedDate,
					ItemType = isUrl ? Strings.ShortcutWebLinkFileType.GetLocalizedResource() : Strings.Shortcut.GetLocalizedResource(),
					ItemPath = itemPath,
					FormatSizeFromBytes = true,
					FileSizeBytes = itemSizeBytes,
					TargetPath = shInfo.TargetPath,
					Arguments = shInfo.Arguments,
					WorkingDirectory = shInfo.WorkingDirectory,
					RunAsAdmin = shInfo.RunAsAdmin,
					ShowWindowCommand = shInfo.ShowWindowCommand,
					IsUrl = isUrl,
				};
			}
			else
			{
				return new ShortcutItem(null)
				{
					PrimaryItemAttribute = shInfo.IsFolder ? StorageItemTypes.Folder : StorageItemTypes.File,
					FileExtension = itemFileExtension,
					IsHiddenItem = isHidden,
					Opacity = opacity,
					FileImage = null,
					LoadFileIcon = false,
					ItemNameRaw = itemName,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateAccessedReal = itemLastAccessDate,
					ItemDateCreatedReal = itemCreatedDate,
					ItemType = isUrl ? Strings.ShortcutWebLinkFileType.GetLocalizedResource() : Strings.Shortcut.GetLocalizedResource(),
					ItemPath = itemPath,
					FormatSizeFromBytes = true,
					FileSizeBytes = itemSizeBytes,
					TargetPath = shInfo.TargetPath,
					Arguments = shInfo.Arguments,
					WorkingDirectory = shInfo.WorkingDirectory,
					RunAsAdmin = shInfo.RunAsAdmin,
					ShowWindowCommand = shInfo.ShowWindowCommand,
					IsUrl = isUrl,
				};
			}
		}

		private static async ValueTask<ListedItem?> CreateZipOrRegularFileAsync(
			string itemName,
			string itemPath,
			string? itemFileExtension,
			string itemType,
			bool isHidden,
			double opacity,
			DateTime itemModifiedDate,
			DateTime itemLastAccessDate,
			DateTime itemCreatedDate,
			long itemSizeBytes,
			bool isGitRepo)
		{
			if (await ZipStorageFolder.CheckDefaultZipApp(itemPath))
			{
				return new ZipItem(null)
				{
					PrimaryItemAttribute = StorageItemTypes.Folder, // Treat zip files as folders
					FileExtension = itemFileExtension,
					FileImage = null,
					LoadFileIcon = false,
					ItemNameRaw = itemName,
					IsHiddenItem = isHidden,
					Opacity = opacity,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateAccessedReal = itemLastAccessDate,
					ItemDateCreatedReal = itemCreatedDate,
					ItemType = itemType,
					ItemPath = itemPath,
					FormatSizeFromBytes = true,
					FileSizeBytes = itemSizeBytes
				};
			}

			return CreateRegularFileItem(
				itemName,
				itemPath,
				itemFileExtension,
				itemType,
				isHidden,
				opacity,
				itemModifiedDate,
				itemLastAccessDate,
				itemCreatedDate,
				itemSizeBytes,
				isGitRepo);
		}

		private static ListedItem CreateRegularFileItem(
			string itemName,
			string itemPath,
			string? itemFileExtension,
			string itemType,
			bool isHidden,
			double opacity,
			DateTime itemModifiedDate,
			DateTime itemLastAccessDate,
			DateTime itemCreatedDate,
			long itemSizeBytes,
			bool isGitRepo)
		{
			if (isGitRepo)
			{
				return new GitItem()
				{
					PrimaryItemAttribute = StorageItemTypes.File,
					FileExtension = itemFileExtension,
					FileImage = null,
					LoadFileIcon = false,
					ItemNameRaw = itemName,
					IsHiddenItem = isHidden,
					Opacity = opacity,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateAccessedReal = itemLastAccessDate,
					ItemDateCreatedReal = itemCreatedDate,
					ItemType = itemType,
					ItemPath = itemPath,
					FormatSizeFromBytes = true,
					FileSizeBytes = itemSizeBytes
				};
			}
			else
			{
				return new ListedItem(null)
				{
					PrimaryItemAttribute = StorageItemTypes.File,
					FileExtension = itemFileExtension,
					FileImage = null,
					LoadFileIcon = false,
					ItemNameRaw = itemName,
					IsHiddenItem = isHidden,
					Opacity = opacity,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateAccessedReal = itemLastAccessDate,
					ItemDateCreatedReal = itemCreatedDate,
					ItemType = itemType,
					ItemPath = itemPath,
					FormatSizeFromBytes = true,
					FileSizeBytes = itemSizeBytes
				};
			}
		}

		private static bool TryFileTimeToDateTimeUtc(System.Runtime.InteropServices.ComTypes.FILETIME fileTime, out DateTime result)
		{
			long ticks = ((long)(uint)fileTime.dwHighDateTime << 32) | (uint)fileTime.dwLowDateTime;
			// DateTime.MaxValue in FILETIME ticks is 2,650,467,743,999,999,999
			if ((ulong)ticks > 2650467743999999999UL)
			{
				result = default;
				return false;
			}

			result = DateTime.FromFileTimeUtc(ticks);
			return true;
		}

		private static bool IsShortcutOrUrlExtension(string? extension)
			=> extension is not null &&
				(extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
				extension.Equals(".url", StringComparison.OrdinalIgnoreCase));

		private static bool IsBrowsableZipExtension(string? extension)
			=> extension is not null &&
				(extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) ||
				extension.Equals(".7z", StringComparison.OrdinalIgnoreCase) ||
				extension.Equals(".rar", StringComparison.OrdinalIgnoreCase) ||
				extension.Equals(".tar", StringComparison.OrdinalIgnoreCase) ||
				extension.Equals(".gz", StringComparison.OrdinalIgnoreCase) ||
				extension.Equals(".lzh", StringComparison.OrdinalIgnoreCase) ||
				extension.Equals(".mrpack", StringComparison.OrdinalIgnoreCase) ||
				extension.Equals(".jar", StringComparison.OrdinalIgnoreCase));
	}
}
