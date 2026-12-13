// Copyright (c) Files Community
// Licensed under the MIT License.

using Files.Shared.Extensions;
using System.Buffers;
using System.Buffers.Binary;
using Windows.Win32.UI.WindowsAndMessaging;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.UI.Controls;
using Windows.Win32.UI.Shell;

namespace Files.Storage;

public static class ShellImage
{
	private static readonly ConcurrentDictionary<(string File, int Index, int Size), IconFileInfo> _iconCache = new();
	public static SafeHandle ExtractIconHandle(string file, int index, uint size, out HRESULT result)
	{
		result = PInvoke.SHDefExtractIcon(file, -index, 0, out var large, out var small, size);
		using var smallIcon = small;
		return large;
	}

	public static IList<IconFileInfo> ExtractSelectedIconsFromDLL(string file, IList<int> indexes, int iconSize = 48)
	{
		var iconsList = new List<IconFileInfo>();

		foreach (int index in indexes)
		{
			if (_iconCache.TryGetValue((file, index, iconSize), out var iconInfo))
			{
				iconsList.Add(iconInfo);
			}
			else
			{
				// This is merely to pass into the function and is unneeded otherwise
				var result = PInvoke.SHDefExtractIcon(file, -1 * index, 0, out var largeIcon, out var smallIcon, Convert.ToUInt32(iconSize));
				using var icon = largeIcon;
				using var icon2 = smallIcon;
				if (result == HRESULT.S_OK)
				{
					byte[]? bitmapData = ConvertHIconToBmpBytes(icon);
					if (bitmapData is null)
						continue;
					iconInfo = new IconFileInfo(bitmapData, index);
					_iconCache[(file, index, iconSize)] = iconInfo;
					iconsList.Add(iconInfo);
				}
			}
		}

		return iconsList;
	}

	private static readonly Lock _iconOverlayLock = new();
	private static readonly ConcurrentDictionary<(int OverlayIndex, int ImageListSize), byte[]> _overlayIconCache = new();
	private static readonly ConcurrentDictionary<(int IconIndex, int ImageListSize), byte[]> _sysIconCache = new();

	public static void ClearIconCaches()
	{
		_overlayIconCache.Clear();
		_sysIconCache.Clear();
	}

	// Maps a target pixel size to a system image list (SHIL_*): 16 -> SMALL, 32 -> LARGE, 48 -> EXTRALARGE, larger -> JUMBO
	private static int GetImageListForSize(int size) => size switch
	{
		<= 16 => 1,
		<= 32 => 0,
		<= 48 => 2,
		_ => 4,
	};

	public static byte[]? GetIconOverlay(string? path, int size, bool isDirectory)
	{
		if (path is null)
			return null;

		SHFILEINFOW shFileInfo = default;
		const SHGFI_FLAGS flags = SHGFI_FLAGS.SHGFI_OVERLAYINDEX | SHGFI_FLAGS.SHGFI_ICON | SHGFI_FLAGS.SHGFI_SYSICONINDEX | SHGFI_FLAGS.SHGFI_ICONLOCATION;

		try
		{
			nuint result = PInvoke.SHGetFileInfo(path, isDirectory ? FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY : 0, ref shFileInfo, flags);
			if (result is 0)
				return null;

			if (!shFileInfo.hIcon.IsNull)
				PInvoke.DestroyIcon(shFileInfo.hIcon);

			var overlayIdx = (shFileInfo.iIcon >> 24) & 0xFF;
			if (overlayIdx == 0)
				return null;

			var imageListSize = GetImageListForSize(size);
			var cacheKey = (overlayIdx, imageListSize);
			if (_overlayIconCache.TryGetValue(cacheKey, out var cachedOverlay))
				return cachedOverlay;

			lock (_iconOverlayLock)
			{
				if (_overlayIconCache.TryGetValue(cacheKey, out cachedOverlay))
					return cachedOverlay;

				if (PInvoke.SHGetImageList<IImageList>(imageListSize, out var imageList).Failed)
					return null;

				imageList.GetOverlayImage(overlayIdx, out int overlayImage).ThrowOnFailure();
				imageList.GetIcon(overlayImage, 1, out var overlayHandle).ThrowOnFailure();
				using var hOverlay = overlayHandle;

				if (!hOverlay.IsClosed && !hOverlay.IsInvalid)
				{
					var overlayData = ConvertHIconToBmpBytes(hOverlay);
					if (overlayData is not null)
						_overlayIconCache[cacheKey] = overlayData;

					return overlayData;
				}
			}
		}
		catch (Exception)
		{
			return null;
		}

		return null;
	}

	private static readonly Lock _iconLock = new();

	public static byte[]? GetDriveRootIcon(string path)
	{
		SHFILEINFOW info = default;
		var result = PInvoke.SHGetFileInfo(path, 0, ref info, SHGFI_FLAGS.SHGFI_ICON | SHGFI_FLAGS.SHGFI_ADDOVERLAYS);
		using var icon = new DestroyIconSafeHandle(info.hIcon, ownsHandle: true);
		if (result == 0)
			return null;

		return ConvertHIconToBmpBytes(icon);
	}

	/// <summary>
	/// Returns an icon if returnIconOnly is true, otherwise a thumbnail will be returned if available.
	/// </summary>
	/// <param name="path"></param>
	/// <param name="size"></param>
	/// <param name="isFolder"></param>
	/// <param name="iconOptions"></param>
	/// <returns></returns>
	public static unsafe byte[]? GetIcon(
		string? path,
		int size,
		bool isFolder,
		IconOptions iconOptions)
	{
		if (string.IsNullOrWhiteSpace(path))
			return null;

		byte[]? iconData = null;

		// Attempt to get file icon/thumbnail using IShellItemImageFactory GetImage
		using var shellItem = SafetyExtensions.IgnoreExceptions(()
			=> ShellPath.Open(path));

		if (shellItem is not null && shellItem.IShellItem is IShellItemImageFactory shellFactory)
		{
			var flags = SIIGBF.SIIGBF_BIGGERSIZEOK;

			if (iconOptions.HasFlag(IconOptions.ReturnIconOnly))
				flags |= SIIGBF.SIIGBF_ICONONLY;

			if (iconOptions.HasFlag(IconOptions.ReturnThumbnailOnly))
				flags |= SIIGBF.SIIGBF_THUMBNAILONLY;

			if (iconOptions.HasFlag(IconOptions.ReturnOnlyIfCached))
				flags |= SIIGBF.SIIGBF_INCACHEONLY;

			HBITMAP hbitmap = default;
			var hres = shellFactory.GetImage(new(size, size), flags, &hbitmap);
			try
			{
				if (hres == HRESULT.S_OK)
					iconData = ConvertHBitmapToBmpBytes(hbitmap);
			}
			finally
			{
				if (!hbitmap.IsNull)
					PInvoke.DeleteObject(hbitmap);
			}
		}

		if (iconData is not null || iconOptions.HasFlag(IconOptions.ReturnThumbnailOnly))
			return iconData;

		SHFILEINFOW shfi = default;
		const SHGFI_FLAGS shgfiFlags = SHGFI_FLAGS.SHGFI_OVERLAYINDEX | SHGFI_FLAGS.SHGFI_ICON | SHGFI_FLAGS.SHGFI_SYSICONINDEX | SHGFI_FLAGS.SHGFI_ICONLOCATION | SHGFI_FLAGS.SHGFI_USEFILEATTRIBUTES;

		// Cannot access file, use file attributes
		var ret = PInvoke.SHGetFileInfo(path, isFolder ? FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_DIRECTORY : 0, ref shfi, shgfiFlags);
		if (ret is 0)
			return null;

		if (!shfi.hIcon.IsNull)
			PInvoke.DestroyIcon(shfi.hIcon);

		var imageListSize = GetImageListForSize(size);
		var iconIdx = shfi.iIcon & 0xFFFFFF;
		if (iconIdx != 0)
		{
			var cacheKey = (iconIdx, imageListSize);
			if (_sysIconCache.TryGetValue(cacheKey, out var cachedIcon))
				return cachedIcon;

			lock (_iconLock)
			{
				if (_sysIconCache.TryGetValue(cacheKey, out cachedIcon))
					return cachedIcon;

				if (PInvoke.SHGetImageList<IImageList>(imageListSize, out var imageList).Failed)
					return null;

				// Could not fetch thumbnail, load simple icon
				imageList.GetIcon(iconIdx, 1, out var iconHandle).ThrowOnFailure();
				using var hIcon = iconHandle;
				if (!hIcon.IsClosed && !hIcon.IsInvalid)
				{
					iconData = ConvertHIconToBmpBytes(hIcon);
					if (iconData is not null)
						_sysIconCache[cacheKey] = iconData;
				}
			}

			return iconData;
		}

		if (isFolder)
		{
			// Could not fetch icon, load generic folder icon
			var icons = ExtractSelectedIconsFromDLL(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "imageres.dll"), [2], size);
			return icons.SingleOrDefault(x => x.Index == 2)?.IconData;
		}
		else
		{
			// Could not fetch icon, load generic file icon
			var icons = ExtractSelectedIconsFromDLL(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shell32.dll"), [1], size);
			return icons.SingleOrDefault(x => x.Index == 1)?.IconData;
		}
	}

	private const int BmpFileHeaderSize = 14;
	private const int BmpV5InfoHeaderSize = 124;
	private const int BmpV5HeaderTotalSize = BmpFileHeaderSize + BmpV5InfoHeaderSize;

	private static void WriteBmpV5Header(byte[] buffer, int width, int height, int pixelDataLength)
	{
		Span<byte> header = buffer.AsSpan(0, BmpV5HeaderTotalSize);

		// BITMAPFILEHEADER (14 bytes)
		header[0] = (byte)'B';
		header[1] = (byte)'M';
		BinaryPrimitives.WriteUInt32LittleEndian(header[2..], (uint)(BmpV5HeaderTotalSize + pixelDataLength));
		BinaryPrimitives.WriteUInt32LittleEndian(header[10..], BmpV5HeaderTotalSize);

		// BITMAPV5HEADER (124 bytes, bottom-up 32bpp BGRA with BI_BITFIELDS alpha mask and LCS_sRGB)
		BinaryPrimitives.WriteUInt32LittleEndian(header[14..], BmpV5InfoHeaderSize);
		BinaryPrimitives.WriteInt32LittleEndian(header[18..], width);
		BinaryPrimitives.WriteInt32LittleEndian(header[22..], height);
		BinaryPrimitives.WriteUInt16LittleEndian(header[26..], 1); // bV5Planes
		BinaryPrimitives.WriteUInt16LittleEndian(header[28..], 32); // bV5BitCount
		BinaryPrimitives.WriteUInt32LittleEndian(header[30..], 3u); // BI_BITFIELDS
		BinaryPrimitives.WriteUInt32LittleEndian(header[34..], (uint)pixelDataLength); // bV5SizeImage
		BinaryPrimitives.WriteUInt32LittleEndian(header[54..], 0x00FF0000u); // bV5RedMask
		BinaryPrimitives.WriteUInt32LittleEndian(header[58..], 0x0000FF00u); // bV5GreenMask
		BinaryPrimitives.WriteUInt32LittleEndian(header[62..], 0x000000FFu); // bV5BlueMask
		BinaryPrimitives.WriteUInt32LittleEndian(header[66..], 0xFF000000u); // bV5AlphaMask
		BinaryPrimitives.WriteUInt32LittleEndian(header[70..], 0x73524742u); // LCS_sRGB ("sRGB")
	}

	private static unsafe byte[]? ConvertHBitmapToBmpBytes(HBITMAP hBitmap)
	{
		if (hBitmap.IsNull)
			return null;

		try
		{
			BITMAP bmp = default;
			if (PInvoke.GetObject(hBitmap, sizeof(BITMAP), &bmp) == 0)
				return null;

			int width = bmp.bmWidth;
			int height = Math.Abs(bmp.bmHeight);
			if (width <= 0 || height <= 0)
				return null;

			long pixelDataLengthLong = (long)width * height * 4;
			if (pixelDataLengthLong <= 0 || pixelDataLengthLong > int.MaxValue - BmpV5HeaderTotalSize)
				return null;

			int pixelDataLength = (int)pixelDataLengthLong;
			byte[] buffer = new byte[BmpV5HeaderTotalSize + pixelDataLength];
			WriteBmpV5Header(buffer, width, height, pixelDataLength);

			HDC hdc = PInvoke.GetDC(HWND.Null);
			if (hdc.IsNull)
				return null;

			try
			{
				BITMAPINFO bmi = default;
				bmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
				bmi.bmiHeader.biWidth = width;
				bmi.bmiHeader.biHeight = height;
				bmi.bmiHeader.biPlanes = 1;
				bmi.bmiHeader.biBitCount = 32;
				bmi.bmiHeader.biCompression = 0; // BI_RGB

				fixed (byte* pBuffer = buffer)
				{
					if (PInvoke.GetDIBits(hdc, hBitmap, 0, (uint)height, pBuffer + BmpV5HeaderTotalSize, &bmi, DIB_USAGE.DIB_RGB_COLORS) == 0)
						return null;
				}
			}
			finally
			{
				PInvoke.ReleaseDC(HWND.Null, hdc);
			}

			Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan(BmpV5HeaderTotalSize, pixelDataLength));
			if (bmp.bmBitsPixel < 32)
			{
				for (int i = 0; i < pixels.Length; i++)
					pixels[i] |= 0xFF000000u;
			}
			else
			{
				bool hasAlpha = false;
				bool hasColor = false;
				for (int i = 0; i < pixels.Length; i++)
				{
					uint p = pixels[i];
					if ((p & 0xFF000000u) != 0)
					{
						hasAlpha = true;
						break;
					}
					if (p != 0)
						hasColor = true;
				}

				// Legacy 32bpp BGRX shell bitmaps leave every alpha byte at 0; promote them to opaque
				if (!hasAlpha && hasColor)
				{
					for (int i = 0; i < pixels.Length; i++)
						pixels[i] |= 0xFF000000u;
				}
			}

			return buffer;
		}
		catch
		{
			return null;
		}
	}

	private static unsafe byte[]? ConvertHIconToBmpBytes(SafeHandle iconHandle)
	{
		if (iconHandle.IsInvalid || iconHandle.IsClosed)
			return null;

		bool refAdded = false;
		try
		{
			iconHandle.DangerousAddRef(ref refAdded);
			HICON hIcon = new(iconHandle.DangerousGetHandle());
			if (hIcon.IsNull)
				return null;

			ICONINFO iconInfo = default;
			if (!PInvoke.GetIconInfo(hIcon, &iconInfo))
				return null;

			try
			{
				if (!iconInfo.hbmColor.IsNull)
					return ConvertColorIconBitmapsToBmpBytes(iconInfo.hbmColor, iconInfo.hbmMask);

				if (!iconInfo.hbmMask.IsNull)
					return ConvertMonochromeIconMaskToBmpBytes(iconInfo.hbmMask);

				return null;
			}
			finally
			{
				if (!iconInfo.hbmColor.IsNull)
					PInvoke.DeleteObject(iconInfo.hbmColor);
				if (!iconInfo.hbmMask.IsNull)
					PInvoke.DeleteObject(iconInfo.hbmMask);
			}
		}
		catch
		{
			return null;
		}
		finally
		{
			if (refAdded)
				iconHandle.DangerousRelease();
		}
	}

	private static unsafe byte[]? ConvertColorIconBitmapsToBmpBytes(HBITMAP hbmColor, HBITMAP hbmMask)
	{
		BITMAP colorBmp = default;
		if (PInvoke.GetObject(hbmColor, sizeof(BITMAP), &colorBmp) == 0)
			return null;

		int width = colorBmp.bmWidth;
		int height = Math.Abs(colorBmp.bmHeight);
		if (width <= 0 || height <= 0)
			return null;

		long pixelDataLengthLong = (long)width * height * 4;
		if (pixelDataLengthLong <= 0 || pixelDataLengthLong > int.MaxValue - BmpV5HeaderTotalSize)
			return null;

		int pixelDataLength = (int)pixelDataLengthLong;
		byte[] buffer = new byte[BmpV5HeaderTotalSize + pixelDataLength];
		WriteBmpV5Header(buffer, width, height, pixelDataLength);

		HDC hdc = PInvoke.GetDC(HWND.Null);
		if (hdc.IsNull)
			return null;

		try
		{
			BITMAPINFO bmi = default;
			bmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
			bmi.bmiHeader.biWidth = width;
			bmi.bmiHeader.biHeight = height;
			bmi.bmiHeader.biPlanes = 1;
			bmi.bmiHeader.biBitCount = 32;
			bmi.bmiHeader.biCompression = 0; // BI_RGB

			fixed (byte* pBuffer = buffer)
			{
				if (PInvoke.GetDIBits(hdc, hbmColor, 0, (uint)height, pBuffer + BmpV5HeaderTotalSize, &bmi, DIB_USAGE.DIB_RGB_COLORS) == 0)
					return null;
			}

			Span<uint> pixels = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan(BmpV5HeaderTotalSize, pixelDataLength));
			bool hasAlpha = false;
			if (colorBmp.bmBitsPixel >= 32)
			{
				for (int i = 0; i < pixels.Length; i++)
				{
					if ((pixels[i] & 0xFF000000u) != 0)
					{
						hasAlpha = true;
						break;
					}
				}
			}

			if (!hasAlpha)
			{
				bool appliedMask = false;
				if (!hbmMask.IsNull)
				{
					BITMAP maskBmp = default;
					if (PInvoke.GetObject(hbmMask, sizeof(BITMAP), &maskBmp) != 0 &&
						maskBmp.bmWidth == width &&
						Math.Abs(maskBmp.bmHeight) >= height)
					{
						byte[] maskBuffer = ArrayPool<byte>.Shared.Rent(pixelDataLength);
						try
						{
							BITMAPINFO maskBmi = default;
							maskBmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
							maskBmi.bmiHeader.biWidth = width;
							maskBmi.bmiHeader.biHeight = height;
							maskBmi.bmiHeader.biPlanes = 1;
							maskBmi.bmiHeader.biBitCount = 32;
							maskBmi.bmiHeader.biCompression = 0; // BI_RGB

							fixed (byte* pMask = maskBuffer)
							{
								if (PInvoke.GetDIBits(hdc, hbmMask, 0, (uint)height, pMask, &maskBmi, DIB_USAGE.DIB_RGB_COLORS) != 0)
								{
									ReadOnlySpan<uint> maskPixels = MemoryMarshal.Cast<byte, uint>(maskBuffer.AsSpan(0, pixelDataLength));
									for (int i = 0; i < pixels.Length; i++)
									{
										if ((maskPixels[i] & 0x00FFFFFFu) == 0)
											pixels[i] |= 0xFF000000u;
										else
											pixels[i] = 0u;
									}
									appliedMask = true;
								}
							}
						}
						finally
						{
							ArrayPool<byte>.Shared.Return(maskBuffer);
						}
					}
				}

				if (!appliedMask)
				{
					for (int i = 0; i < pixels.Length; i++)
						pixels[i] |= 0xFF000000u;
				}
			}

			return buffer;
		}
		finally
		{
			PInvoke.ReleaseDC(HWND.Null, hdc);
		}
	}

	private static unsafe byte[]? ConvertMonochromeIconMaskToBmpBytes(HBITMAP hbmMask)
	{
		BITMAP maskBmp = default;
		if (PInvoke.GetObject(hbmMask, sizeof(BITMAP), &maskBmp) == 0)
			return null;

		int width = maskBmp.bmWidth;
		int totalHeight = Math.Abs(maskBmp.bmHeight);
		int height = totalHeight / 2;
		if (width <= 0 || height <= 0)
			return null;

		long pixelDataLengthLong = (long)width * height * 4;
		long totalMaskBytesLong = (long)width * totalHeight * 4;
		if (pixelDataLengthLong <= 0 ||
			pixelDataLengthLong > int.MaxValue - BmpV5HeaderTotalSize ||
			totalMaskBytesLong > int.MaxValue)
			return null;

		int pixelDataLength = (int)pixelDataLengthLong;
		int totalMaskBytes = (int)totalMaskBytesLong;
		byte[] buffer = new byte[BmpV5HeaderTotalSize + pixelDataLength];
		WriteBmpV5Header(buffer, width, height, pixelDataLength);

		HDC hdc = PInvoke.GetDC(HWND.Null);
		if (hdc.IsNull)
			return null;

		byte[] maskBuffer = ArrayPool<byte>.Shared.Rent(totalMaskBytes);
		try
		{
			BITMAPINFO bmi = default;
			bmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
			bmi.bmiHeader.biWidth = width;
			bmi.bmiHeader.biHeight = totalHeight;
			bmi.bmiHeader.biPlanes = 1;
			bmi.bmiHeader.biBitCount = 32;
			bmi.bmiHeader.biCompression = 0; // BI_RGB

			fixed (byte* pMask = maskBuffer)
			{
				if (PInvoke.GetDIBits(hdc, hbmMask, 0, (uint)totalHeight, pMask, &bmi, DIB_USAGE.DIB_RGB_COLORS) == 0)
					return null;
			}

			int pixelCount = width * height;
			ReadOnlySpan<uint> maskPixels = MemoryMarshal.Cast<byte, uint>(maskBuffer.AsSpan(0, totalMaskBytes));
			Span<uint> outPixels = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan(BmpV5HeaderTotalSize, pixelDataLength));
			// Bottom-up DIB: rows 0..height-1 are the XOR mask (bottom half of source); rows height..2*height-1 are the AND mask (top half)
			for (int i = 0; i < pixelCount; i++)
			{
				bool andBit = (maskPixels[pixelCount + i] & 0x00FFFFFFu) != 0;
				if (andBit)
				{
					outPixels[i] = 0u;
				}
				else
				{
					bool xorBit = (maskPixels[i] & 0x00FFFFFFu) != 0;
					outPixels[i] = xorBit ? 0xFFFFFFFFu : 0xFF000000u;
				}
			}

			return buffer;
		}
		finally
		{
			ArrayPool<byte>.Shared.Return(maskBuffer);
			PInvoke.ReleaseDC(HWND.Null, hdc);
		}
	}

	public static Bitmap? GetBitmapFromHBitmap(HBITMAP hBitmap)
	{
		try
		{
			Bitmap bmp = Image.FromHbitmap((IntPtr)hBitmap);
			if (Image.GetPixelFormatSize(bmp.PixelFormat) < 32)
				return bmp;

			Rectangle bmBounds = new Rectangle(0, 0, bmp.Width, bmp.Height);
			var bmpData = bmp.LockBits(bmBounds, ImageLockMode.ReadOnly, bmp.PixelFormat);

			if (IsAlphaBitmap(bmpData))
			{
				var alpha = GetAlphaBitmapFromBitmapData(bmpData);

				bmp.UnlockBits(bmpData);
				bmp.Dispose();

				return alpha;
			}

			bmp.UnlockBits(bmpData);

			return bmp;
		}
		catch
		{
			return null;
		}
	}

	public static Bitmap? GetBitmapFromHIcon(SafeHandle iconHandle)
	{
		if (iconHandle.IsInvalid || iconHandle.IsClosed)
			return null;

		try
		{
			using var icon = (Icon)Icon.FromHandle(iconHandle.DangerousGetHandle()).Clone();
			return icon.ToBitmap();
		}
		catch
		{
			return null;
		}
	}

	private static Bitmap GetAlphaBitmapFromBitmapData(BitmapData bmpData)
	{
		using var tmp = new Bitmap(bmpData.Width, bmpData.Height, bmpData.Stride, PixelFormat.Format32bppArgb, bmpData.Scan0);
		Bitmap clone = new Bitmap(tmp.Width, tmp.Height, tmp.PixelFormat);

		using (Graphics gr = Graphics.FromImage(clone))
		{
			gr.DrawImage(tmp, new Rectangle(0, 0, clone.Width, clone.Height));
		}

		return clone;
	}

	private static bool IsAlphaBitmap(BitmapData bmpData)
	{
		for (int y = 0; y <= bmpData.Height - 1; y++)
		{
			for (int x = 0; x <= bmpData.Width - 1; x++)
			{
				Color pixelColor = Color.FromArgb(
					Marshal.ReadInt32(bmpData.Scan0, (bmpData.Stride * y) + (4 * x)));

				if (pixelColor.A < 255)
					return true;
			}
		}

		return false;
	}
}
