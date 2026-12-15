// Copyright 2026 The AnkhSVN Project
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
// http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ankh.Commands;
using Ankh.Selection;
using Ankh.VS;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using DrawingColor = System.Drawing.Color;
using MediaColor = System.Windows.Media.Color;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using SharpSvn;

namespace Ankh.UI.Annotate
{
    internal sealed class AnnotationMargin : Canvas, IWpfTextViewMargin
    {
        public const string MarginName = "AnkhSVNAnnotationMargin";

        readonly IWpfTextView _textView;
        readonly string _fileName;
        readonly IAnkhServiceProvider _context;
        readonly IVsTrackSelectionEx _selectionTracker;
        readonly AnnotationSelectionContainer _selectionContainer;
        readonly List<MarginRegion> _regions = new List<MarginRegion>();
        bool _disposed;
        MarginRegion _selectedRegion;
        Brush _surfaceBackgroundBrush;
        Brush _surfaceForegroundBrush;
        Brush _borderBrush;
        Brush _selectionBackgroundBrush;
        Brush _selectionForegroundBrush;

        public AnnotationMargin(IWpfTextView textView, string fileName, AnnotationDocument document)
        {
            _textView = textView ?? throw new ArgumentNullException(nameof(textView));
            _fileName = fileName ?? throw new ArgumentNullException(nameof(fileName));
            if (document == null)
                throw new ArgumentNullException(nameof(document));

            _context = document.Context;
            _selectionTracker = _context.GetService<IVsTrackSelectionEx>(typeof(SVsTrackSelectionEx));
            _selectionContainer = new AnnotationSelectionContainer(SelectSource);

            Width = 175;
            ClipToBounds = true;

            UpdateZoom();
            RefreshThemeBrushes();
            BuildRegions(document);
            ApplyTheme();

            VSColorTheme.ThemeChanged += OnVsThemeChanged;

            PreviewMouseRightButtonDown += OnPreviewMouseRightButtonDown;
            PreviewMouseRightButtonUp += OnPreviewMouseRightButtonUp;
            ContextMenuOpening += OnContextMenuOpening;

            _textView.LayoutChanged += OnLayoutChanged;
            _textView.ZoomLevelChanged += OnZoomLevelChanged;
            _textView.Closed += OnTextViewClosed;
            Loaded += OnLoaded;
            SizeChanged += OnMarginSizeChanged;
        }

        void BuildRegions(AnnotationDocument document)
        {
            Dictionary<long, AnnotateSource> sources = new Dictionary<long, AnnotateSource>();
            MarginRegion current = null;

            foreach (SvnBlameEventArgs blame in document.BlameResult)
            {
                AnnotateSource source;
                if (!sources.TryGetValue(blame.Revision, out source))
                {
                    source = new AnnotateSource(blame, document.Origin);
                    sources.Add(blame.Revision, source);
                }

                int line = checked((int)blame.LineNumber);
                if (current == null || !ReferenceEquals(current.Source, source))
                {
                    MarginRegion newRegion = new MarginRegion(line, source, CreateRegionElement(source));
                    newRegion.Element.MouseLeftButtonDown += delegate
                    {
                        SelectRegion(newRegion);
                    };
                    _regions.Add(newRegion);
                    Children.Add(newRegion.Element);
                    current = newRegion;
                }
                else
                {
                    current.EndLine = line;
                }
            }
        }

        Border CreateRegionElement(AnnotateSource source)
        {
            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(45) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock revision = CreateTextBlock(source.Revision >= 0
                ? source.Revision.ToString(CultureInfo.CurrentCulture)
                : string.Empty);
            revision.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(revision, 0);

            TextBlock author = CreateTextBlock(source.Author ?? string.Empty);
            author.Margin = new Thickness(5, 0, 5, 0);
            Grid.SetColumn(author, 1);

            TextBlock date = CreateTextBlock(source.Revision >= 0
                ? source.Time.ToShortDateString()
                : string.Empty);
            Grid.SetColumn(date, 2);

            grid.Children.Add(revision);
            grid.Children.Add(author);
            grid.Children.Add(date);

            return new Border
            {
                Background = _surfaceBackgroundBrush,
                BorderBrush = _borderBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(3, 0, 3, 0),
                ClipToBounds = true,
                Child = grid,
                ToolTip = CreateToolTip(source)
            };
        }

        TextBlock CreateTextBlock(string text)
        {
            return new TextBlock
            {
                Text = text,
                Foreground = _surfaceForegroundBrush,
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap
            };
        }

        static string CreateToolTip(AnnotateSource source)
        {
            if (source.Revision < 0)
                return AnnotateResources.LocalChange;

            string text = string.Format(
                CultureInfo.CurrentCulture,
                "Revision: {0}\nAuthor: {1}\nTime: {2}",
                source.Revision,
                source.Author,
                source.Time);

            if (!string.IsNullOrEmpty(source.LogMessage))
                text += "\n\n" + source.LogMessage;

            return text;
        }

        void OnPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_disposed || e == null)
                return;

            MarginRegion region = FindRegionAt(e.GetPosition(this));
            if (region == null)
                return;

            // Claim the press before the native editor sees it. Selection is intentionally
            // not published until button-up so one right-click produces one selection change
            // before the menu is opened.
            e.Handled = true;
        }

        void OnPreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_disposed || e == null)
                return;

            MarginRegion region = FindRegionAt(e.GetPosition(this));
            if (region == null)
                return;

            e.Handled = true;

            // Publish the clicked revision once, on button-up, then open the menu while
            // Ankh's selection context is scoped to this exact selection container.
            // This prevents the native VS editor from replacing the logical Annotate
            // selection while menu commands are queried or executed.
            Point screenPoint = PointToScreen(e.GetPosition(this));
            SelectRegion(region);
            ShowContextMenu(screenPoint);
        }

        void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            // The annotation margin owns right-click behavior. Suppress the editor's
            // fallback context menu if WPF subsequently raises ContextMenuOpening.
            e.Handled = true;
        }

        MarginRegion FindRegionAt(Point point)
        {
            foreach (MarginRegion region in _regions)
            {
                if (region.Element.Visibility != Visibility.Visible)
                    continue;

                double top = GetTop(region.Element);
                if (double.IsNaN(top))
                    continue;

                double height = region.Element.ActualHeight > 0
                    ? region.Element.ActualHeight
                    : region.Element.Height;

                if (height > 0 && point.Y >= top && point.Y < top + height)
                    return region;
            }

            return null;
        }

        void SelectRegion(MarginRegion region)
        {
            if (_selectedRegion != null)
            {
                _selectedRegion.Element.Background = _surfaceBackgroundBrush;
                SetTextBrush(_selectedRegion.Element, _surfaceForegroundBrush);
            }

            _selectedRegion = region;
            if (_selectedRegion != null)
            {
                _selectedRegion.Element.Background = _selectionBackgroundBrush;
                SetTextBrush(_selectedRegion.Element, _selectionForegroundBrush);
            }

            SelectSource(_selectedRegion != null ? _selectedRegion.Source : null);
        }

        void SelectSource(AnnotateSource source)
        {
            _selectionContainer.Selected = source;

            if (_selectionTracker != null)
                _selectionTracker.OnSelectChange(_selectionContainer);
        }

        void ShowContextMenu(Point screenPoint)
        {
            if (_context == null)
                return;

            IAnkhCommandService commandService = _context.GetService<IAnkhCommandService>();
            if (commandService == null)
                return;

            ISelectionContextEx selectionContext =
                _context.GetService<ISelectionContextEx>(typeof(ISelectionContext));

            if (selectionContext == null)
            {
                commandService.ShowContextMenu(
                    AnkhCommandMenu.AnnotateContextMenu,
                    (int)Math.Round(screenPoint.X),
                    (int)Math.Round(screenPoint.Y));
                return;
            }

            using (selectionContext.PushSelectionContainer(_selectionContainer))
            {
                commandService.ShowContextMenu(
                    AnkhCommandMenu.AnnotateContextMenu,
                    (int)Math.Round(screenPoint.X),
                    (int)Math.Round(screenPoint.Y));
            }
        }

        void OnVsThemeChanged(ThemeChangedEventArgs e)
        {
            if (_disposed)
                return;

            ThreadHelper.JoinableTaskFactory
                .RunAsync(async delegate
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();

                    if (!_disposed)
                        ApplyTheme();
                })
                .FileAndForget("AnkhSVN/AnnotationMargin/ApplyTheme");
        }

        void ApplyTheme()
        {
            if (_disposed)
                return;

            RefreshThemeBrushes();
            Background = _surfaceBackgroundBrush;

            foreach (MarginRegion region in _regions)
            {
                bool selected = ReferenceEquals(region, _selectedRegion);
                region.Element.BorderBrush = _borderBrush;
                region.Element.Background = selected
                    ? _selectionBackgroundBrush
                    : _surfaceBackgroundBrush;
                SetTextBrush(
                    region.Element,
                    selected ? _selectionForegroundBrush : _surfaceForegroundBrush);
            }
        }

        void RefreshThemeBrushes()
        {
            _surfaceBackgroundBrush = GetVsBrush(
                __VSSYSCOLOREX.VSCOLOR_TOOLWINDOW_BACKGROUND,
                SystemColors.ControlBrush);
            _surfaceForegroundBrush = GetVsBrush(
                __VSSYSCOLOREX.VSCOLOR_TOOLWINDOW_TEXT,
                SystemColors.ControlTextBrush);
            _borderBrush = GetVsBrush(
                (__VSSYSCOLOREX)__VSSYSCOLOREX3.VSCOLOR_COMBOBOX_BORDER,
                SystemColors.ControlDarkBrush);
            _selectionBackgroundBrush = GetVsBrush(
                (__VSSYSCOLOREX)__VSSYSCOLOREX3.VSCOLOR_HIGHLIGHT,
                SystemColors.HighlightBrush);
            _selectionForegroundBrush = GetVsBrush(
                (__VSSYSCOLOREX)__VSSYSCOLOREX3.VSCOLOR_HIGHLIGHTTEXT,
                SystemColors.HighlightTextBrush);
        }

        Brush GetVsBrush(__VSSYSCOLOREX colorId, Brush fallback)
        {
            IAnkhVSColor colors = _context.GetService<IAnkhVSColor>();
            DrawingColor color;
            if (colors == null || !colors.TryGetColor(colorId, out color))
                return fallback;

            SolidColorBrush brush = new SolidColorBrush(
                MediaColor.FromArgb(color.A, color.R, color.G, color.B));
            brush.Freeze();
            return brush;
        }

        static void SetTextBrush(Border border, Brush brush)
        {
            Grid grid = border.Child as Grid;
            if (grid == null)
                return;

            foreach (UIElement child in grid.Children)
            {
                TextBlock text = child as TextBlock;
                if (text != null)
                    text.Foreground = brush;
            }
        }

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            RefreshLayout();
        }

        void OnMarginSizeChanged(object sender, SizeChangedEventArgs e)
        {
            RefreshLayout();
        }

        void OnLayoutChanged(object sender, TextViewLayoutChangedEventArgs e)
        {
            RefreshLayout();
        }

        void OnZoomLevelChanged(object sender, ZoomLevelChangedEventArgs e)
        {
            if (_disposed)
                return;

            UpdateZoom();
            RefreshLayout();
        }

        // The editor only zooms its own content, not the margins around it. All text view
        // coordinates are unzoomed, so this margin has to apply the same scale itself to
        // stay aligned with the code lines.
        void UpdateZoom()
        {
            double scale = _textView.ZoomLevel / 100.0;
            LayoutTransform = new ScaleTransform(scale, scale);
        }

        void RefreshLayout()
        {
            if (_disposed || !_textView.VisualElement.IsVisible)
                return;

            ITextSnapshot snapshot = _textView.TextSnapshot;
            ITextViewLineCollection lines = _textView.TextViewLines;
            if (snapshot == null || lines == null || lines.Count == 0)
            {
                HideAllRegions();
                return;
            }

            Height = Math.Max(0, _textView.ViewportHeight);

            ITextViewLine firstVisibleLine = lines.FirstVisibleLine;
            ITextViewLine lastVisibleLine = lines.LastVisibleLine;
            if (firstVisibleLine == null || lastVisibleLine == null)
            {
                HideAllRegions();
                return;
            }

            foreach (MarginRegion region in _regions)
            {
                if (region.StartLine < 0 || region.EndLine < region.StartLine ||
                    region.StartLine >= snapshot.LineCount || region.EndLine >= snapshot.LineCount)
                {
                    region.Element.Visibility = Visibility.Collapsed;
                    continue;
                }

                ITextSnapshotLine startLine = snapshot.GetLineFromLineNumber(region.StartLine);
                ITextSnapshotLine endLine = snapshot.GetLineFromLineNumber(region.EndLine);

                if (endLine.EndIncludingLineBreak.Position <= firstVisibleLine.Start.Position ||
                    startLine.Start.Position >= lastVisibleLine.EndIncludingLineBreak.Position)
                {
                    region.Element.Visibility = Visibility.Collapsed;
                    continue;
                }

                double regionTop;
                if (startLine.Start.Position < firstVisibleLine.Start.Position)
                {
                    regionTop = _textView.ViewportTop;
                }
                else
                {
                    ITextViewLine startViewLine = _textView.GetTextViewLineContainingBufferPosition(startLine.Start);
                    if (startViewLine == null)
                    {
                        region.Element.Visibility = Visibility.Collapsed;
                        continue;
                    }
                    regionTop = startViewLine.Top;
                }

                double regionBottom;
                if (endLine.EndIncludingLineBreak.Position > lastVisibleLine.EndIncludingLineBreak.Position)
                {
                    regionBottom = _textView.ViewportTop + _textView.ViewportHeight;
                }
                else
                {
                    int endPosition = Math.Max(endLine.Start.Position, endLine.End.Position - 1);
                    SnapshotPoint endPoint = new SnapshotPoint(snapshot, endPosition);
                    ITextViewLine endViewLine = _textView.GetTextViewLineContainingBufferPosition(endPoint);
                    if (endViewLine == null)
                    {
                        region.Element.Visibility = Visibility.Collapsed;
                        continue;
                    }
                    regionBottom = endViewLine.Bottom;
                }

                AnnotationRegionLayout layout = AnnotationLayoutCalculator.Calculate(
                    regionTop,
                    regionBottom,
                    _textView.ViewportTop,
                    _textView.ViewportHeight);

                if (!layout.IsVisible)
                {
                    region.Element.Visibility = Visibility.Collapsed;
                    continue;
                }

                region.Element.Visibility = Visibility.Visible;
                region.Element.Width = Width;
                region.Element.Height = layout.Height;
                SetTop(region.Element, layout.Top);
            }
        }

        void HideAllRegions()
        {
            foreach (MarginRegion region in _regions)
                region.Element.Visibility = Visibility.Collapsed;
        }

        void OnTextViewClosed(object sender, EventArgs e)
        {
            AnnotationDocumentRegistry.Unregister(_fileName);
            Dispose();
        }

        public FrameworkElement VisualElement
        {
            get
            {
                ThrowIfDisposed();
                return this;
            }
        }

        public double MarginSize
        {
            get
            {
                ThrowIfDisposed();
                return (ActualWidth > 0 ? ActualWidth : Width) * _textView.ZoomLevel / 100.0;
            }
        }

        public bool Enabled
        {
            get
            {
                ThrowIfDisposed();
                return true;
            }
        }

        public ITextViewMargin GetTextViewMargin(string marginName)
        {
            return string.Equals(marginName, MarginName, StringComparison.OrdinalIgnoreCase)
                ? this
                : null;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            VSColorTheme.ThemeChanged -= OnVsThemeChanged;
            PreviewMouseRightButtonDown -= OnPreviewMouseRightButtonDown;
            PreviewMouseRightButtonUp -= OnPreviewMouseRightButtonUp;
            ContextMenuOpening -= OnContextMenuOpening;
            _textView.LayoutChanged -= OnLayoutChanged;
            _textView.ZoomLevelChanged -= OnZoomLevelChanged;
            _textView.Closed -= OnTextViewClosed;
            Loaded -= OnLoaded;
            SizeChanged -= OnMarginSizeChanged;
            Children.Clear();
            GC.SuppressFinalize(this);
        }

        void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(MarginName);
        }

        [ComVisible(true)]
        [ComDefaultInterface(typeof(ISelectionContainer))]
        [ClassInterface(ClassInterfaceType.None)]
        sealed class AnnotationSelectionContainer : ISelectionContainer
        {
            readonly Action<AnnotateSource> _selectSource;

            public AnnotationSelectionContainer(Action<AnnotateSource> selectSource)
            {
                _selectSource = selectSource ?? throw new ArgumentNullException(nameof(selectSource));
            }

            public AnnotateSource Selected { get; set; }

            public int CountObjects(uint dwFlags, out uint pc)
            {
                if (dwFlags != (uint)Constants.GETOBJS_SELECTED &&
                    dwFlags != (uint)Constants.GETOBJS_ALL)
                {
                    pc = 0;
                    return unchecked((int)0x80004005); // E_FAIL
                }

                pc = Selected != null ? 1u : 0u;
                return 0;
            }

            public int GetObjects(uint dwFlags, uint cObjects, object[] apUnkObjects)
            {
                if (dwFlags != (uint)Constants.GETOBJS_SELECTED &&
                    dwFlags != (uint)Constants.GETOBJS_ALL)
                    return unchecked((int)0x80004005); // E_FAIL

                if (apUnkObjects == null)
                    return unchecked((int)0x80004003); // E_POINTER

                if (cObjects == 0)
                    return 0;

                if (Selected == null || cObjects != 1 || apUnkObjects.Length < 1)
                    return unchecked((int)0x80004005); // E_FAIL

                apUnkObjects[0] = Selected;
                return 0;
            }

            public int SelectObjects(uint cSelect, object[] apUnkSelect, uint dwFlags)
            {
                if (cSelect == 0)
                {
                    _selectSource(null);
                    return 0;
                }

                if (cSelect != 1 || apUnkSelect == null || apUnkSelect.Length < 1)
                    return unchecked((int)0x80004005); // E_FAIL

                AnnotateSource source = apUnkSelect[0] as AnnotateSource;
                if (source == null)
                    return unchecked((int)0x80004002); // E_NOINTERFACE

                _selectSource(source);
                return 0;
            }
        }

        sealed class MarginRegion
        {
            public MarginRegion(int line, AnnotateSource source, Border element)
            {
                StartLine = EndLine = line;
                Source = source;
                Element = element;
            }

            public int StartLine { get; }
            public int EndLine { get; set; }
            public AnnotateSource Source { get; }
            public Border Element { get; }
        }
    }
}
