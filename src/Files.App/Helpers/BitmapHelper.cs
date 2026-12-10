// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using System.IO;
using System.Runtime.CompilerServices;
using Windows.Foundation.Metadata;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Files.App.Helpers
{
	internal static class BitmapHelper
	{
		private sealed class DecodedImageCacheEntry(DispatcherQueue dispatcherQueue)
		{
			public DispatcherQueue DispatcherQueue { get; } = dispatcherQueue;
			public BitmapImage? Image { get; set; }
			public Task<BitmapImage?>? DecodeTask { get; set; }
		}

		// Shares decoded BitmapImage instances when callers pass identical cached byte[] references (e.g. shell overlays and system icons)
		private static readonly ConditionalWeakTable<byte[], DecodedImageCacheEntry> _decodedBitmapCache = new();

		internal static void ClearDecodedBitmapCache()
			=> _decodedBitmapCache.Clear();

		public static Task<BitmapImage?> ToBitmapAsync(this byte[]? data, int decodeSize = -1)
		{
			if (data is null || data.Length == 0)
				return Task.FromResult<BitmapImage?>(null);

			if (decodeSize <= 0 && DispatcherQueue.GetForCurrentThread() is { } dispatcherQueue)
			{
				if (_decodedBitmapCache.TryGetValue(data, out var existing))
				{
					if (Equals(existing.DispatcherQueue, dispatcherQueue))
					{
						if (existing.Image is { } cachedImage)
							return Task.FromResult<BitmapImage?>(cachedImage);

						if (existing.DecodeTask is { } pendingTask)
							return pendingTask;
					}
					else
					{
						return DecodeBitmapAsync(data, decodeSize);
					}
				}

				var entry = new DecodedImageCacheEntry(dispatcherQueue);
				if (_decodedBitmapCache.TryAdd(data, entry))
				{
					var decodeTask = DecodeAndCacheAsync(data, entry);
					if (!decodeTask.IsCompleted)
						entry.DecodeTask = decodeTask;

					return decodeTask;
				}

				if (_decodedBitmapCache.TryGetValue(data, out existing) && Equals(existing.DispatcherQueue, dispatcherQueue))
				{
					if (existing.Image is { } cachedImage)
						return Task.FromResult<BitmapImage?>(cachedImage);

					if (existing.DecodeTask is { } pendingTask)
						return pendingTask;
				}
			}

			return DecodeBitmapAsync(data, decodeSize);
		}

		private static async Task<BitmapImage?> DecodeAndCacheAsync(byte[] data, DecodedImageCacheEntry entry)
		{
			var image = await DecodeBitmapAsync(data, -1);
			if (image is not null)
			{
				entry.Image = image;
				entry.DecodeTask = null;
			}
			else
			{
				entry.DecodeTask = null;
				_decodedBitmapCache.Remove(data);
			}

			return image;
		}

		private static async Task<BitmapImage?> DecodeBitmapAsync(byte[] data, int decodeSize)
		{
			try
			{
				using var ms = new MemoryStream(data, writable: false);
				var image = new BitmapImage();
				if (decodeSize > 0)
				{
					image.DecodePixelWidth = decodeSize;
					image.DecodePixelHeight = decodeSize;
				}
				image.DecodePixelType = DecodePixelType.Logical;
				await image.SetSourceAsync(ms.AsRandomAccessStream());
				return image;
			}
			catch (Exception)
			{
				return null;
			}
		}

		/// <summary>
		/// Rotates the image at the specified file path.
		/// </summary>
		/// <param name="filePath">The file path to the image.</param>
		/// <param name="rotation">The rotation direction.</param>
		/// <remarks>
		/// https://learn.microsoft.com/uwp/api/windows.graphics.imaging.bitmapdecoder?view=winrt-22000
		/// https://learn.microsoft.com/uwp/api/windows.graphics.imaging.bitmapencoder?view=winrt-22000
		/// </remarks>
		public static async Task RotateAsync(string filePath, BitmapRotation rotation)
		{
			try
			{
				if (string.IsNullOrEmpty(filePath))
				{
					return;
				}

				var file = await StorageHelpers.ToStorageItem<IStorageFile>(filePath);
				if (file is null)
				{
					return;
				}

				var fileStreamRes = await FilesystemTasks.Wrap(() => file.OpenAsync(FileAccessMode.ReadWrite).AsTask());
				using IRandomAccessStream? fileStream = fileStreamRes.Result;
				if (fileStream is null)
				{
					return;
				}

				BitmapDecoder decoder = await BitmapDecoder.CreateAsync(fileStream);
				using var memStream = new InMemoryRandomAccessStream();
				BitmapEncoder encoder = await BitmapEncoder.CreateForTranscodingAsync(memStream, decoder);

				for (int i = 0; i < decoder.FrameCount - 1; i++)
				{
					encoder.BitmapTransform.Rotation = rotation;
					await encoder.GoToNextFrameAsync();
				}

				encoder.BitmapTransform.Rotation = rotation;

				await encoder.FlushAsync();

				memStream.Seek(0);
				fileStream.Seek(0);
				fileStream.Size = 0;

				await RandomAccessStream.CopyAsync(memStream, fileStream);
			}
			catch (Exception ex)
			{
				var errorDialog = new ContentDialog()
				{
					Title = Strings.FailedToRotateImage.GetLocalizedResource(),
					Content = ex.Message,
					PrimaryButtonText = Strings.OK.GetLocalizedResource(),
				};

				if (ApiInformation.IsApiContractPresent("Windows.Foundation.UniversalApiContract", 8))
					errorDialog.XamlRoot = MainWindow.Instance.Content.XamlRoot;

				await errorDialog.TryShowAsync();
			}
		}

		/// <summary>
		/// This function encodes a software bitmap with the specified encoder and saves it to a file
		/// </summary>
		/// <param name="softwareBitmap"></param>
		/// <param name="outputFile"></param>
		/// <param name="encoderId">The guid of the image encoder type</param>
		/// <returns></returns>
		public static async Task SaveSoftwareBitmapToFileAsync(SoftwareBitmap softwareBitmap, BaseStorageFile outputFile, Guid encoderId)
		{
			using IRandomAccessStream stream = await outputFile.OpenAsync(FileAccessMode.ReadWrite);
			// Create an encoder with the desired format
			BitmapEncoder encoder = await BitmapEncoder.CreateAsync(encoderId, stream);

			// Set the software bitmap
			encoder.SetSoftwareBitmap(softwareBitmap);

			try
			{
				await encoder.FlushAsync();
			}
			catch (Exception err)
			{
				const int WINCODEC_ERR_UNSUPPORTEDOPERATION = unchecked((int)0x88982F81);
				switch (err.HResult)
				{
					case WINCODEC_ERR_UNSUPPORTEDOPERATION:
						// If the encoder does not support writing a thumbnail, then try again
						// but disable thumbnail generation.
						encoder.IsThumbnailGenerated = false;
						break;

					default:
						throw;
				}
			}

			if (encoder.IsThumbnailGenerated == false)
			{
				await encoder.FlushAsync();
			}
		}
	}
}
