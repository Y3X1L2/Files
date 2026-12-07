// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using WinRT;

namespace Files.App.UserControls.Selection
{
	/// <summary>
	/// Adds drag selection to a ListView, GridView or DataGrid
	/// </summary>
	public class RectangleSelection
	{
		private readonly double MinSelectionDelta = 5;

		protected Rectangle selectionRectangle;
		protected SelectionState selectionState;

		protected RectangleSelection(Rectangle selectionRectangle)
		{
			this.selectionRectangle = selectionRectangle;
		}

		/// <summary>
		/// Adds drag selection to a ListView, GridView or DataGrid
		/// </summary>
		/// <param name="uiElement">Underlying UI element. Can derive from ListViewBase or DataGrid</param>
		/// <param name="selectionRectangle">Rectangle inside a Canvas</param>
		/// <param name="selectionChanged">SelectionChanged event associated with uiElement</param>
		/// <returns></returns>
		[DynamicWindowsRuntimeCast(typeof(ListViewBase))]
		public static RectangleSelection Create(FrameworkElement uiElement, Rectangle selectionRectangle, SelectionChangedEventHandler? selectionChanged = null)
		{
			if (uiElement is ListViewBase listView)
			{
				return new RectangleSelection_ListViewBase(listView, selectionRectangle, selectionChanged);
			}
			else
			{
				throw new ArgumentException("uiElement must derive from ListViewBase or DataGrid");
			}
		}

		public delegate void SelectionStatusHandler(object sender, EventArgs e);

		public event SelectionStatusHandler? SelectionStarted;

		public event SelectionStatusHandler? SelectionEnded;

		protected void OnSelectionStarted()
		{
			SelectionStarted?.Invoke(this, EventArgs.Empty);
		}

		protected void OnSelectionEnded()
		{
			SelectionEnded?.Invoke(this, EventArgs.Empty);
		}

		public enum SelectionState
		{
			Inactive,
			Starting,
			Active
		}

		protected void DrawRectangle(Rect bounds, Point offset)
		{
			Canvas.SetLeft(selectionRectangle, bounds.IsEmpty ? 0 : bounds.X - offset.X);
			Canvas.SetTop(selectionRectangle, bounds.IsEmpty ? 0 : bounds.Y - offset.Y);
			selectionRectangle.Width = bounds.IsEmpty ? 0 : bounds.Width;
			selectionRectangle.Height = bounds.IsEmpty ? 0 : bounds.Height;
		}

		protected bool HasMovedMinimalDelta(double originalX, double originalY, double currentX, double currentY)
		{
			var deltaX = Math.Abs(originalX - currentX);
			var deltaY = Math.Abs(originalY - currentY);
			return deltaX > MinSelectionDelta || deltaY > MinSelectionDelta;
		}
	}
}
