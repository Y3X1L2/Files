// Copyright (c) Files Community
// Licensed under the MIT License.

using Windows.Storage;

namespace Files.App.Utils.Storage
{
	public static class SortingHelper
	{
		public static Func<ListedItem, object?> GetSortFunc(SortOption directorySortOption)
		{
			return directorySortOption switch
			{
				SortOption.Name => item => item.Name,
				SortOption.DateModified => item => item.ItemDateModifiedReal,
				SortOption.DateCreated => item => item.ItemDateCreatedReal,
				SortOption.FileType => item => item.ItemType,
				SortOption.Size => item => item.FileSizeBytes,
				SortOption.SyncStatus => item => item.SyncStatusString,
				SortOption.FileTag => item => item.FileTags?.FirstOrDefault(),
				SortOption.Path => item => item.ItemPath,
				SortOption.OriginalFolder => item => (item as RecycleBinItem)?.ItemOriginalFolder,
				SortOption.DateDeleted => item => (item as RecycleBinItem)?.ItemDateDeletedReal,
				_ => item => item.Name,
			};
		}

		public static Comparison<ListedItem> GetComparison(SortOption directorySortOption, SortDirection directorySortDirection,
			bool sortDirectoriesAlongsideFiles, bool sortFilesFirst, string? sortPropertyId = null)
		{
			var ascending = directorySortDirection == SortDirection.Ascending;

			Dictionary<string, int>? tagOrder = null;
			if (directorySortOption == SortOption.FileTag)
			{
				tagOrder = new();
				foreach (var tag in Ioc.Default.GetRequiredService<IFileTagsSettingsService>().FileTagList)
					tagOrder.TryAdd(tag.Uid ?? string.Empty, tagOrder.Count);
			}

			int TagRank(ListedItem item)
			{
				var rank = int.MaxValue;
				if (item.FileTags is { } tags)
					foreach (var id in tags)
						rank = Math.Min(rank, tagOrder!.GetValueOrDefault(id, int.MaxValue));
				return rank;
			}

			var columnComparer = directorySortOption == SortOption.Property
				? new ColumnValueComparer(NaturalStringComparer.GetForProcessor()) : null;

			return (x, y) =>
			{
				if (ReferenceEquals(x, y))
					return 0;

				if (!sortDirectoriesAlongsideFiles)
				{
					var xAfter = SortAfterOtherItems(x, sortFilesFirst);
					var yAfter = SortAfterOtherItems(y, sortFilesFirst);
					if (xAfter != yAfter)
						return xAfter ? 1 : -1;
				}

				int cmp;
				switch (directorySortOption)
				{
					case SortOption.Name:
						cmp = NaturalStringComparer.CompareStrings(x.Name, y.Name);
						return cmp == 0 ? 0 : (ascending ? cmp : (cmp > 0 ? -1 : 1));

					case SortOption.DateModified:
						cmp = x.ItemDateModifiedReal.CompareTo(y.ItemDateModifiedReal);
						break;

					case SortOption.DateCreated:
						cmp = x.ItemDateCreatedReal.CompareTo(y.ItemDateCreatedReal);
						break;

					case SortOption.FileType:
						cmp = string.Compare(x.ItemType, y.ItemType, StringComparison.CurrentCulture);
						break;

					case SortOption.Size:
						cmp = x.FileSizeBytes.CompareTo(y.FileSizeBytes);
						break;

					case SortOption.SyncStatus:
						cmp = string.Compare(x.SyncStatusString, y.SyncStatusString, StringComparison.CurrentCulture);
						break;

					case SortOption.FileTag:
					{
						var xEmpty = x.FileTags is not { Length: > 0 };
						var yEmpty = y.FileTags is not { Length: > 0 };
						if (xEmpty != yEmpty)
							return xEmpty ? 1 : -1;
						cmp = TagRank(x).CompareTo(TagRank(y));
						break;
					}

					case SortOption.Property when !string.IsNullOrEmpty(sortPropertyId):
					{
						var left = ColumnValueHelper.GetValue(x, sortPropertyId);
						var right = ColumnValueHelper.GetValue(y, sortPropertyId);
						var empty = ColumnValueHelper.IsEmpty(left).CompareTo(ColumnValueHelper.IsEmpty(right));
						if (empty != 0)
							return empty;
						cmp = columnComparer!.Compare(left, right);
						break;
					}

					case SortOption.Path:
						cmp = string.Compare(x.ItemPath, y.ItemPath, StringComparison.CurrentCulture);
						break;

					case SortOption.OriginalFolder:
						cmp = string.Compare((x as RecycleBinItem)?.ItemOriginalFolder, (y as RecycleBinItem)?.ItemOriginalFolder, StringComparison.CurrentCulture);
						break;

					case SortOption.DateDeleted:
						cmp = Nullable.Compare((x as RecycleBinItem)?.ItemDateDeletedReal, (y as RecycleBinItem)?.ItemDateDeletedReal);
						break;

					default:
						cmp = NaturalStringComparer.CompareStrings(x.Name, y.Name);
						return cmp == 0 ? 0 : (ascending ? cmp : (cmp > 0 ? -1 : 1));
				}

				if (cmp != 0)
					return ascending ? cmp : (cmp > 0 ? -1 : 1);

				cmp = NaturalStringComparer.CompareStrings(x.Name, y.Name);
				return cmp == 0 ? 0 : (ascending ? cmp : (cmp > 0 ? -1 : 1));
			};
		}

		public static IEnumerable<ListedItem> OrderFileList(IList<ListedItem> filesAndFolders, SortOption directorySortOption, SortDirection directorySortDirection,
			bool sortDirectoriesAlongsideFiles, bool sortFilesFirst, string? sortPropertyId = null)
		{
			var list = new List<ListedItem>(filesAndFolders);
			if (list.Count > 1)
				list.Sort(GetComparison(directorySortOption, directorySortDirection, sortDirectoriesAlongsideFiles, sortFilesFirst, sortPropertyId));

			return list;
		}

		private static bool SortAfterOtherItems(ListedItem item, bool sortFilesFirst)
			=> (item.PrimaryItemAttribute == StorageItemTypes.File || item.IsShortcut || item.IsArchive) ^ sortFilesFirst;
	}
}
