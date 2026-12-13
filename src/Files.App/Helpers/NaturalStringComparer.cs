// Copyright (c) Files Community
// Licensed under the MIT License.

using System.Globalization;
using System.Runtime.CompilerServices;

namespace Files.App.Helpers
{
	// Credit: https://github.com/GihanSoft/NaturalStringComparer
	public sealed class NaturalStringComparer
	{
		private static readonly NaturalComparer currentCultureIgnoreCaseComparer = new(StringComparison.CurrentCultureIgnoreCase);

		public static IComparer<object?> GetForProcessor()
		{
			return currentCultureIgnoreCaseComparer;
		}

		public static int CompareStrings(string? x, string? y)
		{
			return currentCultureIgnoreCaseComparer.Compare(x, y);
		}

		/// <summary>
		/// Provides functionality to compare and sort strings in a natural (human-readable) order.
		/// </summary>
		/// <remarks>
		/// This class implements string comparison that respects the natural numeric order in strings,
		/// such as "file10" being ordered after "file2".
		/// It is designed to handle cases where alphanumeric sorting is required.
		/// </remarks>
		private sealed class NaturalComparer : IComparer<object?>, IComparer<string?>, IComparer<ReadOnlyMemory<char>>
		{
			private sealed class AsciiCultureCache(CultureInfo culture, bool isStandardAsciiOrder)
			{
				public readonly CultureInfo Culture = culture;
				public readonly bool IsStandardAsciiOrder = isStandardAsciiOrder;
			}

			private static AsciiCultureCache? asciiCultureCache;

			private readonly StringComparison stringComparison;

			public NaturalComparer(StringComparison stringComparison = StringComparison.Ordinal)
			{
				this.stringComparison = stringComparison;
			}

			public int Compare(object? x, object? y)
			{
				if (x == y) return 0;
				if (x == null) return -1;
				if (y == null) return 1;

				return x switch
				{
					string x1 when y is string y1 => Compare(x1.AsSpan(), y1.AsSpan(), stringComparison),
					IComparable comparable => comparable.CompareTo(y),
					_ => StringComparer.FromComparison(stringComparison).Compare(x, y)
				};
			}

			public int Compare(string? x, string? y)
			{
				if (ReferenceEquals(x, y)) return 0;
				if (x is null) return -1;
				if (y is null) return 1;

				return Compare(x.AsSpan(), y.AsSpan(), stringComparison);
			}

			public int Compare(ReadOnlySpan<char> x, ReadOnlySpan<char> y)
			{
				return Compare(x, y, stringComparison);
			}

			public int Compare(ReadOnlyMemory<char> x, ReadOnlyMemory<char> y)
			{
				return Compare(x.Span, y.Span, stringComparison);
			}

			public static int Compare(ReadOnlySpan<char> x, ReadOnlySpan<char> y, StringComparison stringComparison)
			{
				var asciiLetterFastPath = UseAsciiLetterFastPath(stringComparison);

				// Handle file extensions specially
				int xExtPos = GetExtensionPosition(x);
				int yExtPos = GetExtensionPosition(y);

				// If both have extensions, compare the names first
				if (xExtPos >= 0 && yExtPos >= 0)
				{
					var xName = x.Slice(0, xExtPos);
					var yName = y.Slice(0, yExtPos);

					int nameCompare = CompareWithoutExtension(xName, yName, stringComparison, asciiLetterFastPath);
					if (nameCompare != 0)
						return nameCompare;

					// If names match, compare extensions
					var xExt = x.Slice(xExtPos);
					var yExt = y.Slice(yExtPos);
					if (xExt.SequenceEqual(yExt))
						return 0;

					return xExt.CompareTo(yExt, stringComparison);
				}

				// Original comparison logic for non-extension cases
				return CompareWithoutExtension(x, y, stringComparison, asciiLetterFastPath);
			}

			private static bool UseAsciiLetterFastPath(StringComparison stringComparison)
			{
				if (stringComparison is StringComparison.OrdinalIgnoreCase or StringComparison.InvariantCultureIgnoreCase)
					return true;

				if (stringComparison != StringComparison.CurrentCultureIgnoreCase)
					return false;

				var currentCulture = CultureInfo.CurrentCulture;
				var cached = Volatile.Read(ref asciiCultureCache);
				if (cached is not null && ReferenceEquals(cached.Culture, currentCulture))
					return cached.IsStandardAsciiOrder;

				var isStandard = IsStandardAsciiLetterOrder(currentCulture.CompareInfo);
				Volatile.Write(ref asciiCultureCache, new AsciiCultureCache(currentCulture, isStandard));
				return isStandard;
			}

			private static bool IsStandardAsciiLetterOrder(CompareInfo compareInfo)
			{
				Span<char> lower = stackalloc char[1];
				Span<char> upper = stackalloc char[1];
				Span<char> next = stackalloc char[1];

				for (char c = 'a'; c <= 'z'; c++)
				{
					lower[0] = c;
					upper[0] = (char)(c - 32);
					if (compareInfo.Compare(lower, upper, CompareOptions.IgnoreCase) != 0)
						return false;

					if (c < 'z')
					{
						next[0] = (char)(c + 1);
						if (compareInfo.Compare(lower, next, CompareOptions.IgnoreCase) >= 0)
							return false;
					}
				}

				return true;
			}

			private static int CompareWithoutExtension(ReadOnlySpan<char> x, ReadOnlySpan<char> y, StringComparison stringComparison, bool asciiLetterFastPath)
			{
				var length = Math.Min(x.Length, y.Length);

				for (var i = 0; i < length; i++)
				{
					while (i < x.Length && i < y.Length &&
						(x[i] == '-' || x[i] == '_') && (y[i] == '-' || y[i] == '_') &&
						IsIgnorableSeparator(x, i) && IsIgnorableSeparator(y, i))
					{
						i++;
					}

					if (i >= x.Length || i >= y.Length) break;

					char cx = x[i];
					char cy = y[i];

					if (IsDigitFast(cx) && IsDigitFast(cy))
					{
						var xOut = GetNumber(x.Slice(i), out var xNumAsSpan);
						var yOut = GetNumber(y.Slice(i), out var yNumAsSpan);

						var compareResult = CompareNumValues(xNumAsSpan, yNumAsSpan);

						if (compareResult != 0) return compareResult;

						i = -1;
						length = Math.Min(xOut.Length, yOut.Length);

						x = xOut;
						y = yOut;
						continue;
					}

					// Identical characters always compare equal, skip the expensive culture-aware comparison
					if (cx == cy)
						continue;

					if (asciiLetterFastPath && char.IsAsciiLetter(cx) && char.IsAsciiLetter(cy))
					{
						int diff = (cx | 0x20) - (cy | 0x20);
						if (diff != 0)
							return diff;

						continue;
					}
					// Some cultures order CJK before Latin, unlike File Explorer
					if (IsCjk(x[i]) != IsCjk(y[i]))
						return IsCjk(x[i]) ? 1 : -1;

					var charCompareResult = x.Slice(i, 1).CompareTo(y.Slice(i, 1), stringComparison);
					if (charCompareResult != 0) return charCompareResult;
				}

				return x.Length.CompareTo(y.Length);
			}

			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			private static bool IsDigitFast(char c)
				=> (uint)(c - '0') <= 9u || (c > 0x7F && char.IsDigit(c));

			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			private static bool IsLetterOrDigitFast(char c)
				=> char.IsAsciiLetterOrDigit(c) || (c > 0x7F && char.IsLetterOrDigit(c));
			private static bool IsCjk(char c)
				=> c is (>= '\u3040' and <= '\u312F') or (>= '\u3400' and <= '\u9FFF') or (>= '\uAC00' and <= '\uD7A3');

			private static int GetExtensionPosition(ReadOnlySpan<char> text)
			{
				// Find the last period that's not at the beginning
				for (int i = text.Length - 1; i > 0; i--)
				{
					if (text[i] == '.')
						return i;
				}
				return -1;
			}

			private static bool IsIgnorableSeparator(ReadOnlySpan<char> span, int index)
			{
				if (span[index] != '-' && span[index] != '_') return false;

				// Check bounds before accessing span[index + 1] or span[index - 1]
				if (index == 0) return span.Length > 1 && IsLetterOrDigitFast(span[index + 1]);
				if (index == span.Length - 1) return span.Length > 1 && IsLetterOrDigitFast(span[index - 1]);

				return IsLetterOrDigitFast(span[index - 1]) && IsLetterOrDigitFast(span[index + 1]);
			}


			private static ReadOnlySpan<char> GetNumber(ReadOnlySpan<char> span, out ReadOnlySpan<char> number)
			{
				var i = 0;
				while (i < span.Length && IsDigitFast(span[i]))
				{
					i++;
				}

				number = span.Slice(0, i);
				return span.Slice(i);
			}

			private static int CompareNumValues(ReadOnlySpan<char> numValue1, ReadOnlySpan<char> numValue2)
			{
				var num1AsSpan = numValue1.TrimStart('0');
				var num2AsSpan = numValue2.TrimStart('0');

				if (num1AsSpan.Length < num2AsSpan.Length) return -1;

				if (num1AsSpan.Length > num2AsSpan.Length) return 1;

				var compareResult = num1AsSpan.CompareTo(num2AsSpan, StringComparison.Ordinal);

				if (compareResult != 0) return Math.Sign(compareResult);

				if (numValue2.Length == numValue1.Length) return compareResult;

				return numValue2.Length < numValue1.Length ? -1 : 1; // "033" < "33" == true
			}
		}
	}
}
