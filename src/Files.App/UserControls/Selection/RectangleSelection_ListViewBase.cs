// Copyright (c) Files Community
// Licensed under the MIT License.

using CommunityToolkit.WinUI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.System;
using WinRT;

namespace Files.App.UserControls.Selection
{
	public sealed class RectangleSelection_ListViewBase : RectangleSelection
	{
		private readonly ListViewBase uiElement;
		private readonly SelectionChangedEventHandler? selectionChanged;
		private readonly Dictionary<object, Rect> itemBounds = [];
		private readonly List<object> invalidItems = [];
		private readonly HashSet<object> initialSelection = [];
		private readonly HashSet<object> currentSelection = [];
		private readonly HashSet<object> addedItems = [];
		private readonly HashSet<object> removedItems = [];

		private ScrollViewer? scrollViewer;
		private Pointer? capturedPointer;
		private Point origin;
		private Point pointerPosition;
		private bool invertSelection;
		private bool preserveSelection;
		private bool boundsDirty;
		private bool updateQueued;
		private bool pointerMoved;
		private bool updatingSelection;

		public RectangleSelection_ListViewBase(ListViewBase uiElement, Rectangle selectionRectangle, SelectionChangedEventHandler? selectionChanged = null)
			: base(selectionRectangle)
		{
			this.uiElement = uiElement;
			this.selectionChanged = selectionChanged;
			InitEvents(null, null);
		}

		private void RectangleSelection_PointerPressed(object sender, PointerRoutedEventArgs e)
		{
			if (scrollViewer is null || capturedPointer is not null || e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
				return;

			var point = e.GetCurrentPoint(uiElement);
			if (!point.Properties.IsLeftButtonPressed || !uiElement.CapturePointer(e.Pointer))
				return;

			capturedPointer = e.Pointer;
			pointerPosition = point.Position;
			origin = ToContentPoint(pointerPosition);
			invertSelection = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control);
			preserveSelection = invertSelection || e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift);
			if (preserveSelection)
			{
				initialSelection.UnionWith(uiElement.SelectedItems);
				currentSelection.UnionWith(initialSelection);
			}
			else
			{
				uiElement.SelectedItems.Clear();
			}

			if (selectionChanged is not null)
				uiElement.SelectionChanged -= selectionChanged;

			selectionState = SelectionState.Starting;
			uiElement.SelectionChanged += TrackSelectionChanged;
			uiElement.PointerMoved += RectangleSelection_PointerMoved;
			uiElement.ContainerContentChanging += RectangleSelection_ContainerContentChanging;
			uiElement.SizeChanged += RectangleSelection_InvalidateBounds;
			scrollViewer.ViewChanged += ScrollViewer_ViewChanged;
		}

		private void RectangleSelection_PointerMoved(object sender, PointerRoutedEventArgs e)
		{
			if (capturedPointer?.PointerId != e.Pointer.PointerId)
				return;

			var point = e.GetCurrentPoint(uiElement);
			if (!point.Properties.IsLeftButtonPressed)
				return;

			pointerPosition = point.Position;
			if (selectionState == SelectionState.Starting)
			{
				var contentPoint = ToContentPoint(pointerPosition);
				if (!HasMovedMinimalDelta(origin.X, origin.Y, contentPoint.X, contentPoint.Y))
					return;

				selectionState = SelectionState.Active;
				OnSelectionStarted();
				if (!preserveSelection && currentSelection.Count > 0)
					uiElement.SelectedItems.Clear();

				boundsDirty = true;
			}

			pointerMoved = true;
			QueueUpdate();
		}

		private Point ToContentPoint(Point point) =>
			new(point.X + scrollViewer!.HorizontalOffset, point.Y + scrollViewer.VerticalOffset);

		private void QueueUpdate()
		{
			if (updateQueued)
				return;

			updateQueued = true;
			CompositionTarget.Rendering += OnRendering;
		}

		private void CancelUpdate()
		{
			if (!updateQueued)
				return;

			updateQueued = false;
			CompositionTarget.Rendering -= OnRendering;
		}

		private void OnRendering(object? sender, object e)
		{
			CancelUpdate();
			var scrollAtEdge = pointerMoved;
			pointerMoved = false;
			UpdateSelection(scrollAtEdge);
		}

		private void UpdateSelection(bool scrollAtEdge)
		{
			var scroller = scrollViewer!;
			var offset = new Point(scroller.HorizontalOffset, scroller.VerticalOffset);
			var point = new Point(pointerPosition.X + offset.X, pointerPosition.Y + offset.Y);
			var viewport = new Rect(offset.X, offset.Y, uiElement.ActualWidth, uiElement.ActualHeight);
			var endX = Math.Clamp(point.X, viewport.Left, viewport.Right);
			var bounds = new Rect(
				Math.Min(origin.X, endX),
				Math.Min(origin.Y, point.Y),
				Math.Abs(origin.X - endX),
				Math.Abs(origin.Y - point.Y));

			var visibleBounds = bounds;
			visibleBounds.Intersect(viewport);
			DrawRectangle(visibleBounds, offset);

			if (boundsDirty && uiElement.ItemsPanelRoot is { } panel)
			{
				boundsDirty = false;
				CacheRealizedBounds(panel, offset);
			}

			updatingSelection = true;
			foreach (var (item, itemRect) in itemBounds)
			{
				bool intersects = bounds.Width > 0 && bounds.Height > 0 &&
					bounds.Left < itemRect.Right && bounds.Right > itemRect.Left &&
					bounds.Top < itemRect.Bottom && bounds.Bottom > itemRect.Top;
				bool wasSelected = initialSelection.Contains(item);
				bool shouldSelect = invertSelection ? wasSelected != intersects : wasSelected || intersects;
				if (shouldSelect == currentSelection.Contains(item))
					continue;

				try
				{
					if (shouldSelect)
						uiElement.SelectedItems.Add(item);
					else
						uiElement.SelectedItems.Remove(item);
				}
				catch (ArgumentException)
				{
					// The directory changed while the selection was active.
					invalidItems.Add(item);
				}
				catch (COMException)
				{
					// The list is updating its items.
				}
			}

			updatingSelection = false;
			foreach (var item in invalidItems)
				itemBounds.Remove(item);
			invalidItems.Clear();

			NotifySelectionChanged();

			if (scrollAtEdge)
			{
				const double edgeSize = 20;
				var scrollBy = pointerPosition.Y > viewport.Height - edgeSize
					? Math.Min(pointerPosition.Y - (viewport.Height - edgeSize), 40)
					: -Math.Clamp(edgeSize - pointerPosition.Y, 0, 40);
				if (scrollBy != 0)
					scroller.ChangeView(null, offset.Y + scrollBy, null, false);
			}
		}

		[DynamicWindowsRuntimeCast(typeof(SelectorItem))]
		private void CacheRealizedBounds(DependencyObject element, Point offset)
		{
			if (element is SelectorItem { Content: ListedItem item } container)
			{
				if (container.ActualWidth > 0 && container.ActualHeight > 0)
				{
					var position = container.TransformToVisual(uiElement).TransformPoint(default);
					itemBounds[item] = new Rect(position.X + offset.X, position.Y + offset.Y, container.ActualWidth, container.ActualHeight);
				}

				return;
			}

			for (int i = 0, count = VisualTreeHelper.GetChildrenCount(element); i < count; i++)
				CacheRealizedBounds(VisualTreeHelper.GetChild(element, i), offset);
		}

		private void TrackSelectionChanged(object sender, SelectionChangedEventArgs e)
		{
			foreach (var item in e.RemovedItems)
			{
				currentSelection.Remove(item);
				if (!addedItems.Remove(item))
					removedItems.Add(item);
			}

			foreach (var item in e.AddedItems)
			{
				currentSelection.Add(item);
				if (!removedItems.Remove(item))
					addedItems.Add(item);
			}

			if (!updatingSelection && selectionState == SelectionState.Active)
				QueueUpdate();
		}

		private void NotifySelectionChanged()
		{
			if (selectionChanged is not null && (addedItems.Count > 0 || removedItems.Count > 0))
				selectionChanged(uiElement, new SelectionChangedEventArgs(removedItems.ToList(), addedItems.ToList()));

			addedItems.Clear();
			removedItems.Clear();
		}

		private void InvalidateBounds()
		{
			boundsDirty = true;
			if (selectionState == SelectionState.Active)
				QueueUpdate();
		}

		private void ScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => InvalidateBounds();

		private void RectangleSelection_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs e)
		{
			if (e.Phase == 0)
				InvalidateBounds();
		}

		private void RectangleSelection_InvalidateBounds(object sender, SizeChangedEventArgs e) => InvalidateBounds();

		private void RectangleSelection_PointerReleased(object sender, PointerRoutedEventArgs e) =>
			EndPointerSelection(e, finishAtCurrentPoint: true);

		private void RectangleSelection_PointerCanceled(object sender, PointerRoutedEventArgs e) =>
			EndPointerSelection(e, finishAtCurrentPoint: false);

		[DynamicWindowsRuntimeCast(typeof(ListViewBase))]
		private void EndPointerSelection(PointerRoutedEventArgs e, bool finishAtCurrentPoint)
		{
			if (capturedPointer?.PointerId != e.Pointer.PointerId)
				return;

			if (selectionState == SelectionState.Active && finishAtCurrentPoint)
			{
				pointerPosition = e.GetCurrentPoint(uiElement).Position;
				UpdateSelection(scrollAtEdge: false);
			}

			FinishSelection(e.OriginalSource is ListViewBase);
			e.Handled = true;
		}

		private void FinishSelection(bool focusAfterClick)
		{
			if (capturedPointer is not { } pointer)
				return;

			var wasDragging = selectionState == SelectionState.Active;
			selectionState = SelectionState.Inactive;
			capturedPointer = null;
			CancelUpdate();
			pointerMoved = false;

			uiElement.PointerMoved -= RectangleSelection_PointerMoved;
			uiElement.ContainerContentChanging -= RectangleSelection_ContainerContentChanging;
			uiElement.SizeChanged -= RectangleSelection_InvalidateBounds;
			scrollViewer!.ViewChanged -= ScrollViewer_ViewChanged;
			uiElement.SelectionChanged -= TrackSelectionChanged;
			if (selectionChanged is not null)
				uiElement.SelectionChanged += selectionChanged;
			uiElement.ReleasePointerCapture(pointer);

			DrawRectangle(default, default);
			NotifySelectionChanged();
			if (wasDragging || focusAfterClick)
				OnSelectionEnded();

			itemBounds.Clear();
			initialSelection.Clear();
			currentSelection.Clear();
		}

		private void RectangleSelection_SizeChanged(object sender, SizeChangedEventArgs e)
		{
			scrollViewer ??= DependencyObjectHelpers.FindChild<ScrollViewer>(uiElement, sv => sv.VerticalScrollMode != ScrollMode.Disabled);
			if (scrollViewer is not null)
				uiElement.SizeChanged -= RectangleSelection_SizeChanged;
		}

		private void InitEvents(object? sender, RoutedEventArgs? e)
		{
			if (!uiElement.IsLoaded)
			{
				uiElement.Loaded += InitEvents;
				return;
			}

			uiElement.Loaded -= InitEvents;
			uiElement.Unloaded += (_, _) => FinishSelection(focusAfterClick: false);
			uiElement.PointerPressed += RectangleSelection_PointerPressed;
			uiElement.PointerReleased += RectangleSelection_PointerReleased;
			uiElement.PointerCaptureLost += RectangleSelection_PointerCanceled;
			uiElement.PointerCanceled += RectangleSelection_PointerCanceled;
			scrollViewer = DependencyObjectHelpers.FindChild<ScrollViewer>(uiElement, sv => sv.VerticalScrollMode != ScrollMode.Disabled);
			if (scrollViewer is null)
				uiElement.SizeChanged += RectangleSelection_SizeChanged;
		}
	}
}
