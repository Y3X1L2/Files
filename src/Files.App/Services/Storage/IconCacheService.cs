// Copyright (c) Files Community
// SPDX-License-Identifier: MPL-2.0

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Collections.Concurrent;
using System.IO;

namespace Files.App.Services
{
	internal sealed class IconCacheService : IIconCacheService
	{
		// Dummy path to generate generic icons for files, executables, and shortcuts.
		private static readonly string _dummyPath = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "x46696c6573");

		private readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> _cache = new();
		private readonly ConcurrentDictionary<string, Lazy<Task<BitmapImage?>>> _imageCache = new();

		public Task<byte[]?> GetIconAsync(string? itemPath, string? extension, bool isFolder, uint size)
		{
			var key = GetKey(extension, isFolder, size);
			return GetCachedAsync(_cache, key, () =>
			{
				// Cache generic icons by type across local, virtual and remote locations.
				var iconPath = isFolder ? Environment.SystemDirectory : _dummyPath + extension;
				return Task.Run(() => FileThumbnailHelper.GetIconAsync(iconPath, size, isFolder, IconOptions.ReturnIconOnly));
			});
		}

		public Task<BitmapImage?> GetIconImageAsync(string? itemPath, string? extension, bool isFolder, uint size, bool loadIfMissing = true)
		{
			// BitmapImage has thread affinity, so only the main window's dispatcher may use this cache.
			if (DispatcherQueue.GetForCurrentThread() is null)
				return Task.FromResult<BitmapImage?>(null);

			var key = GetKey(extension, isFolder, size);
			if (!loadIfMissing)
			{
				return _imageCache.TryGetValue(key, out var request) && request.IsValueCreated
					? request.Value
					: Task.FromResult<BitmapImage?>(null);
			}

			return GetCachedAsync(_imageCache, key, async () =>
			{
				var data = await GetIconAsync(itemPath, extension, isFolder, size);
				return data is null ? null : await data.ToBitmapAsync();
			});
		}

		private static string GetKey(string? extension, bool isFolder, uint size)
			=> $"{(isFolder ? ":folder:" : extension?.ToLowerInvariant() ?? ":noext:")}:{size}";

		private static async Task<T?> GetCachedAsync<T>(
			ConcurrentDictionary<string, Lazy<Task<T?>>> cache, string key, Func<Task<T?>> load) where T : class
		{
			// Multiple rows becoming visible together share one Shell request and one bitmap decode per type.
			var request = cache.GetOrAdd(key, static (_, factory) => new Lazy<Task<T?>>(factory), load);
			try
			{
				return await request.Value;
			}
			catch
			{
				cache.TryRemove(new KeyValuePair<string, Lazy<Task<T?>>>(key, request));
				throw;
			}
		}

		public void Clear()
		{
			_cache.Clear();
			_imageCache.Clear();
		}
	}
}
