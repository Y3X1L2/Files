// Copyright (c) Files Community
// SPDX-License-Identifier: MPL-2.0

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;

namespace Files.App.Services
{
	internal sealed class IconCacheService : IIconCacheService
	{
		private sealed class IconKeyComparer : IEqualityComparer<(string Key, uint Size)>
		{
			public static readonly IconKeyComparer Instance = new();

			public bool Equals((string Key, uint Size) x, (string Key, uint Size) y)
				=> x.Size == y.Size && string.Equals(x.Key, y.Key, StringComparison.OrdinalIgnoreCase);

			public int GetHashCode((string Key, uint Size) obj)
				=> HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key), obj.Size);
		}

		private readonly ConcurrentDictionary<(string Key, uint Size), Lazy<Task<byte[]?>>> _cache = new(IconKeyComparer.Instance);
		private readonly ConcurrentDictionary<(string Key, uint Size), Lazy<Task<BitmapImage?>>> _imageCache = new(IconKeyComparer.Instance);

		public Task<byte[]?> GetIconAsync(string? itemPath, string? extension, bool isFolder, uint size)
		{
			var key = GetKey(extension, isFolder, size);
			if (_cache.TryGetValue(key, out var existing))
			{
				var existingTask = existing.Value;
				return existingTask.IsCompletedSuccessfully
					? existingTask
					: AwaitAndEvictOnFaultAsync(_cache, key, existing, existingTask);
			}

			return GetCachedAsync(_cache, key, () => LoadGenericIconAsync(extension, isFolder, (int)key.Size));
		}

		private static async Task<byte[]?> LoadGenericIconAsync(string? extension, bool isFolder, int pixels)
		{
			byte[]? icon;
			try
			{
				var buffer = await Server.IconService.GetGenericIconAsync(extension ?? string.Empty, isFolder, pixels);
				icon = buffer.Length == 0 ? null : buffer.ToArray();
			}
			catch (COMException ex)
			{
				App.Logger.LogInformation(ex, "Could not load a generic icon from the server.");
				return null;
			}

			return icon;
		}

		public Task<BitmapImage?> GetIconImageAsync(string? itemPath, string? extension, bool isFolder, uint size, bool loadIfMissing = true)
		{
			// BitmapImage has thread affinity, so only the main window's dispatcher may use this cache.
			if (DispatcherQueue.GetForCurrentThread() is null)
				return Task.FromResult<BitmapImage?>(null);

			var key = GetKey(extension, isFolder, size);
			if (_imageCache.TryGetValue(key, out var existing))
			{
				if (!loadIfMissing)
				{
					return existing.IsValueCreated
						? existing.Value
						: Task.FromResult<BitmapImage?>(null);
				}

				var existingTask = existing.Value;
				return existingTask.IsCompletedSuccessfully
					? existingTask
					: AwaitAndEvictOnFaultAsync(_imageCache, key, existing, existingTask);
			}

			if (!loadIfMissing)
				return Task.FromResult<BitmapImage?>(null);

			return GetCachedAsync(_imageCache, key, async () =>
			{
				var data = await GetIconAsync(itemPath, extension, isFolder, size);
				return data is null ? null : await data.ToBitmapAsync();
			});
		}

		private static (string Key, uint Size) GetKey(string? extension, bool isFolder, uint size)
			=> (isFolder ? ":folder:" : extension ?? ":noext:", FileThumbnailHelper.SnapToStandardSize(size * App.AppModel.AppWindowDPI));

		private static Task<T?> GetCachedAsync<T>(
			ConcurrentDictionary<(string Key, uint Size), Lazy<Task<T?>>> cache,
			(string Key, uint Size) key,
			Func<Task<T?>> load) where T : class
		{
			// Multiple rows becoming visible together share one Shell request and one bitmap decode per type.
			var request = cache.GetOrAdd(key, static (_, factory) => new Lazy<Task<T?>>(factory), load);
			var task = request.Value;
			if (task.IsCompletedSuccessfully)
				return task;

			return AwaitAndEvictOnFaultAsync(cache, key, request, task);
		}

		private static async Task<T?> AwaitAndEvictOnFaultAsync<T>(
			ConcurrentDictionary<(string Key, uint Size), Lazy<Task<T?>>> cache,
			(string Key, uint Size) key,
			Lazy<Task<T?>> request,
			Task<T?> task) where T : class
		{
			try
			{
				return await task;
			}
			catch
			{
				cache.TryRemove(new KeyValuePair<(string Key, uint Size), Lazy<Task<T?>>>(key, request));
				throw;
			}
		}

		public void Clear()
		{
			_cache.Clear();
			_imageCache.Clear();
			Win32Helper.ClearIconCaches();
			BitmapHelper.ClearDecodedBitmapCache();
		}
	}
}
