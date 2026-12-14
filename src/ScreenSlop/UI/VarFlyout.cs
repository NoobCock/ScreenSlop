using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace ScreenSlop;

internal sealed class VarFlyout
{
    private const double CatRowStep = 34.0;

    private readonly Window _owner;
    private readonly Popup _pop;
    private readonly Grid _card;

    private readonly Border _catPane;
    private readonly Border _catBody;
    private readonly ScaleTransform _catSc = new(1, 1);
    private readonly TranslateTransform _catTr = new(0, 0);
    private readonly Border _catPill;
    private readonly TranslateTransform _catPillTr = new(0, 0);
    private readonly StackPanel _catStack = new();

    private readonly Border _subPane;
    private readonly Border _subBody;
    private readonly ScaleTransform _subAnimSc = new(1, 1);
    private readonly TranslateTransform _subAnimTr = new(0, 0);
    private readonly TranslateTransform _subOffsetTr = new(0, 0);
    private readonly StackPanel _subStack = new();

    private readonly Dictionary<TextBox, NameFmt.CatDef[]> _boxCats = new();
    private readonly Dictionary<TextBox, string> _prevText = new();
    private readonly Dictionary<TextBox, int> _editingPctIdx = new();
    private NameFmt.CatDef[] _curCats = NameFmt.FileCategories;

    private TextBox? _targetBox;
    private FrameworkElement? _anchorElem;
    private bool _anchorIsCaret;
    private double _caretDipX;
    private int _activeCat = -1;
    private string _filterPrefix = "";
    private int _animTok;
    private int _catAnimTok;
    private bool _logicalOpen;
    private bool _openedByTyping;
    private bool _suppressTextWatch;
    private bool _syncQueued;

    public VarFlyout(Window owner)
    {
        _owner = owner;

        var host = new Grid { Margin = new Thickness(16, 14, 16, 20), Focusable = false };
        TextOptions.SetTextFormattingMode(host, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(host, TextRenderingMode.Grayscale);
        _card = new Grid { Focusable = false };
        _card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Left category pane with gliding active pill
        var catInner = new Grid { Focusable = false };
        _catPill = new Border
        {
            Height = 32,
            CornerRadius = new CornerRadius(5),
            Margin = new Thickness(0, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            SnapsToDevicePixels = false,
            UseLayoutRounding = false,
            RenderTransform = _catPillTr
        };
        _catPill.SetResourceReference(Border.BackgroundProperty, "AccentFillColorDefaultBrush");
        catInner.Children.Add(_catPill);
        catInner.Children.Add(_catStack);

        _catPane = MakeMenuShell(catInner, minW: 142, out _catBody);
        _catPane.VerticalAlignment = VerticalAlignment.Top;
        _catPane.RenderTransformOrigin = new Point(0, 0);
        var catTg = new TransformGroup();
        catTg.Children.Add(_catSc);
        catTg.Children.Add(_catTr);
        _catPane.RenderTransform = catTg;
        Grid.SetColumn(_catPane, 0);
        _card.Children.Add(_catPane);

        // Right expanded hint sub-window with independent unfold + vertical follow transforms
        var subScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = 560,
            Focusable = false,
            Content = _subStack
        };
        // Reserve 5 * CatRowStep bottom layout room inside PopupRoot so GPU TranslateTransform Y never clips bottom rows/shadow
        _subPane = MakeMenuShell(subScroll, minW: 294, out _subBody);
        _subPane.Margin = new Thickness(5, 0, 0, CatRowStep * 5);
        _subPane.VerticalAlignment = VerticalAlignment.Top;
        _subPane.RenderTransformOrigin = new Point(0, 0);
        var subTg = new TransformGroup();
        subTg.Children.Add(_subAnimSc);
        subTg.Children.Add(_subAnimTr);
        subTg.Children.Add(_subOffsetTr);
        _subPane.RenderTransform = subTg;
        Grid.SetColumn(_subPane, 1);
        _card.Children.Add(_subPane);

        host.Children.Add(_card);

        _pop = new Popup
        {
            AllowsTransparency = true,
            Placement = PlacementMode.Custom,
            PopupAnimation = PopupAnimation.None,
            StaysOpen = true,
            Focusable = false,
            Child = host
        };
        _pop.CustomPopupPlacementCallback = PlaceFlyout;
        App.Inst.AttachPopupExclusion(_pop);

        _owner.PreviewMouseDown += OnOwnerPreviewMouseDown;
        _owner.PreviewKeyDown += OnOwnerPreviewKeyDown;
        _owner.Deactivated += (_, _) => Hide(animate: false);
        _owner.LocationChanged += (_, _) => Hide(animate: false);
        _owner.SizeChanged += (_, _) => Hide(animate: false);
    }

    public void AttachInputBox(TextBox box, FrameworkElement pairBtn, NameFmt.CatDef[]? categories = null)
    {
        _boxCats[box] = categories ?? NameFmt.FileCategories;
        _prevText[box] = box.Text ?? "";
        _editingPctIdx[box] = -1;

        box.TextChanged += (_, e) => OnBoxTextChanged(box, e);
        box.SelectionChanged += (_, _) => OnBoxSelectionChanged(box);
        box.LostKeyboardFocus += (_, _) =>
        {
            _editingPctIdx[box] = -1;
            if (!_logicalOpen || !ReferenceEquals(_targetBox, box)) return;
            if (_card.IsMouseOver || pairBtn.IsMouseOver) return;
            Hide(animate: App.Inst.Config.AnimUi);
        };
    }

    private NameFmt.CatDef[] CatsFor(TextBox? box)
        => box != null && _boxCats.TryGetValue(box, out var c) ? c : NameFmt.FileCategories;

    private void OnBoxSelectionChanged(TextBox box)
    {
        if (!_suppressTextWatch && _editingPctIdx.TryGetValue(box, out int edIdx) && edIdx >= 0)
        {
            if (!TryGetPercentPrefix(box, out int curPct, out _) || curPct != edIdx)
                _editingPctIdx[box] = -1;
        }
        ScheduleTypingSync(box, requireOpen: true);
    }

    private void OnBoxTextChanged(TextBox box, TextChangedEventArgs e)
    {
        string prevTxt = _prevText.TryGetValue(box, out var pt) ? pt : "";
        string txt = box.Text ?? "";
        _prevText[box] = txt;

        if (_suppressTextWatch || !box.IsVisible) return;

        // Already open from typing '%' in this box -> keep live filtering / auto-closing on backspace
        if (_logicalOpen && _openedByTyping && ReferenceEquals(_targetBox, box))
        {
            ScheduleTypingSync(box, requireOpen: true);
            return;
        }

        bool typedPct = false;
        int typedPctPos = -1;
        bool hadDeletion = false;
        foreach (var ch in e.Changes)
        {
            if (ch.AddedLength == 1 && ch.Offset >= 0 && ch.Offset < txt.Length && txt[ch.Offset] == '%')
            {
                typedPct = true;
                typedPctPos = ch.Offset;
                break;
            }
            if (ch.RemovedLength > 0 && ch.AddedLength == 0)
                hadDeletion = true;
        }

        if (typedPct)
        {
            _editingPctIdx[box] = typedPctPos;
            ScheduleTypingSync(box, requireOpen: false);
            return;
        }

        // Closed after typing an invalid '%xyz' placeholder and now backspacing back to '%' (or valid partial prefix):
        // wake Hint back up, while still staying quiet when backspacing an already-valid complete token like '%ms'!
        if (hadDeletion && TryGetPercentPrefix(box, out int curPctIdx, out _))
        {
            bool recoveringActiveEdit = _editingPctIdx.TryGetValue(box, out int edIdx) && edIdx == curPctIdx;
            bool recoveringInvalidToken = false;
            if (!recoveringActiveEdit && curPctIdx < prevTxt.Length && prevTxt[curPctIdx] == '%')
            {
                string prevToken = ExtractTokenAt(prevTxt, curPctIdx);
                if (prevToken.Length > 1 && !NameFmt.IsKnownToken(prevToken, CatsFor(box)))
                    recoveringInvalidToken = true;
            }

            if (recoveringActiveEdit || recoveringInvalidToken)
            {
                _editingPctIdx[box] = curPctIdx;
                ScheduleTypingSync(box, requireOpen: false);
            }
        }
        else if (!TryGetPercentPrefix(box, out int stillPct, out _) ||
                 !_editingPctIdx.TryGetValue(box, out int activeEd) || activeEd != stillPct)
        {
            _editingPctIdx[box] = -1;
        }
    }

    private static string ExtractTokenAt(string text, int pctIdx)
    {
        if (pctIdx < 0 || pctIdx >= text.Length || text[pctIdx] != '%') return "";
        int end = pctIdx + 1;
        while (end < text.Length && char.IsAsciiLetterOrDigit(text[end]))
            end++;
        return text[pctIdx..end];
    }

    private void ScheduleTypingSync(TextBox box, bool requireOpen)
    {
        if (_suppressTextWatch || !box.IsVisible) return;
        if (requireOpen && (!_logicalOpen || !_openedByTyping || !ReferenceEquals(_targetBox, box))) return;
        bool hasFocus = box.IsKeyboardFocusWithin || ReferenceEquals(FocusManager.GetFocusedElement(_owner), box);
        if (!hasFocus || _syncQueued) return;

        _syncQueued = true;
        box.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            _syncQueued = false;
            if (!_suppressTextWatch && box.IsVisible)
                SyncTypingState(box);
        });
    }

    private void SyncTypingState(TextBox box)
    {
        var cats = CatsFor(box);
        if (TryGetPercentPrefix(box, out int pctIdx, out string prefix) && FindFirstMatchingCategory(prefix, cats, out int matchCat))
        {
            double caretX = 0;
            try
            {
                Rect r = box.GetRectFromCharacterIndex(pctIdx);
                if (!r.IsEmpty && !double.IsNaN(r.Left))
                    caretX = Math.Clamp(r.Left, 0, Math.Max(0, box.ActualWidth - 24));
            }
            catch { }

            _filterPrefix = prefix;
            if (!_logicalOpen || !ReferenceEquals(_targetBox, box) || !_anchorIsCaret)
            {
                _caretDipX = caretX;
                ShowCore(box, box, viaTyping: true, initialCat: matchCat, cats);
            }
            else
            {
                if (!ReferenceEquals(_curCats, cats))
                {
                    _curCats = cats;
                    RebuildCategories();
                    _activeCat = -1;
                }
                if (matchCat != _activeCat)
                    SelectCategory(matchCat, animate: App.Inst.Config.AnimUi);
                else
                    RefreshSubTokens(_activeCat);
            }
        }
        else
        {
            // Keep _editingPctIdx alive when still inside a mistyped '%xyz' token so backspacing back to '%' re-opens Hint!
            bool stillInsideToken = TryGetPercentPrefix(box, out int curPct, out _) &&
                                    _editingPctIdx.TryGetValue(box, out int edIdx) && edIdx == curPct;
            if (!stillInsideToken)
                _editingPctIdx[box] = -1;

            if (_logicalOpen && _openedByTyping && ReferenceEquals(_targetBox, box))
                HideCore(animate: App.Inst.Config.AnimUi, keepEditSession: stillInsideToken);
        }
    }

    private static bool TryGetPercentPrefix(TextBox box, out int pctIdx, out string prefix)
    {
        pctIdx = -1;
        prefix = "";
        string text = box.Text;
        int caret = Math.Clamp(box.CaretIndex, 0, text.Length);
        if (caret == 0 || box.SelectionLength > 0) return false;

        int i = caret - 1;
        while (i >= 0 && char.IsAsciiLetterOrDigit(text[i]))
            i--;

        if (i < 0 || text[i] != '%')
            return false;

        pctIdx = i;
        prefix = text[(i + 1)..caret];
        return true;
    }

    private static bool FindFirstMatchingCategory(string prefix, NameFmt.CatDef[] cats, out int catIdx)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            catIdx = 0;
            return true;
        }

        string want = "%" + prefix;
        for (int c = 0; c < cats.Length; c++)
        {
            foreach (var tk in cats[c].Tokens)
            {
                if (tk.Token.StartsWith(want, StringComparison.OrdinalIgnoreCase))
                {
                    catIdx = c;
                    return true;
                }
            }
        }

        catIdx = -1;
        return false;
    }

    private static Border MakeMenuShell(UIElement content, double minW, out Border bodyOut)
    {
        var wrap = new Grid { MinWidth = minW, Focusable = false };

        var shadow = new Border
        {
            Margin = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Focusable = false,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { ShadowDepth = 4, Direction = 270, Opacity = 0.24, BlurRadius = 14 }
        };
        shadow.SetResourceReference(Border.BackgroundProperty, "ComboBoxDropDownBackground");

        var body = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            Focusable = false,
            Child = content
        };
        body.SetResourceReference(Border.BackgroundProperty, "ComboBoxDropDownBackground");
        body.SetResourceReference(Border.BorderBrushProperty, "ComboBoxDropDownBorderBrush");
        bodyOut = body;

        wrap.Children.Add(shadow);
        wrap.Children.Add(body);
        return new Border { Child = wrap, Focusable = false };
    }

    private CustomPopupPlacement[] PlaceFlyout(Size popupSize, Size targetSize, Point offset)
    {
        var dpi = VisualTreeHelper.GetDpi(_owner);
        double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        if (_anchorIsCaret)
        {
            double xCaret = (_caretDipX - 16.0) * sx;
            double yBelowBox = targetSize.Height + (4.0 - 14.0) * sy;
            double yAboveBox = -popupSize.Height + (20.0 - 4.0) * sy;
            return
            [
                new CustomPopupPlacement(new Point(xCaret, yBelowBox), PopupPrimaryAxis.Horizontal),
                new CustomPopupPlacement(new Point(xCaret, yAboveBox), PopupPrimaryAxis.Horizontal)
            ];
        }

        double xRight = targetSize.Width + (6.0 - 16.0) * sx;
        double yTopAlign = -14.0 * sy;

        double xBelowLeft = targetSize.Width - popupSize.Width + 16.0 * sx;
        double yBelow = targetSize.Height + (4.0 - 14.0) * sy;

        return
        [
            new CustomPopupPlacement(new Point(xRight, yTopAlign), PopupPrimaryAxis.Horizontal),
            new CustomPopupPlacement(new Point(xBelowLeft, yBelow), PopupPrimaryAxis.Vertical)
        ];
    }

    public void Toggle(FrameworkElement anchorBtn, TextBox targetBox, NameFmt.CatDef[]? categories = null)
    {
        if (_logicalOpen && !_anchorIsCaret && ReferenceEquals(_anchorElem, anchorBtn))
        {
            Hide(animate: App.Inst.Config.AnimUi);
            return;
        }
        _filterPrefix = "";
        Show(anchorBtn, targetBox, categories);
    }

    public void Show(FrameworkElement anchorBtn, TextBox targetBox, NameFmt.CatDef[]? categories = null)
    {
        _filterPrefix = "";
        ShowCore(anchorBtn, targetBox, viaTyping: false, initialCat: 0, categories ?? CatsFor(targetBox));
    }

    private void ShowCore(FrameworkElement anchorElem, TextBox targetBox, bool viaTyping, int initialCat, NameFmt.CatDef[] cats)
    {
        bool wasOpen = _pop.IsOpen;
        _anchorElem = anchorElem;
        _targetBox = targetBox;
        _curCats = cats;
        _anchorIsCaret = viaTyping;
        _openedByTyping = viaTyping;
        _logicalOpen = true;
        int tok = ++_animTok;

        RebuildCategories();
        _activeCat = -1;
        SelectCategory(Math.Clamp(initialCat, 0, _curCats.Length - 1), animate: false);

        if (wasOpen && !ReferenceEquals(_pop.PlacementTarget, anchorElem))
            _pop.IsOpen = false;

        _pop.PlacementTarget = anchorElem;
        _card.IsHitTestVisible = true;

        bool anim = App.Inst.Config.AnimUi && _owner.IsVisible;
        if (!anim)
        {
            ResetOpenTransforms();
            _pop.IsOpen = true;
            return;
        }

        ClearOpenAnimations();
        _catPane.Opacity = 0.0;
        _catSc.ScaleX = 0.94;
        _catSc.ScaleY = 0.94;
        _catTr.X = viaTyping ? 0.0 : -12.0;
        _catTr.Y = viaTyping ? -10.0 : -4.0;

        _subPane.Opacity = 0.0;
        _subBody.Opacity = 1.0;
        _subAnimSc.ScaleX = 0.94;
        _subAnimSc.ScaleY = 0.94;
        _subAnimTr.X = -16.0;
        _subAnimTr.Y = 0.0;

        _pop.IsOpen = true;
        _pop.Child?.UpdateLayout();
        _owner.Dispatcher.Invoke(() => { }, DispatcherPriority.Render);

        if (_animTok != tok) return;
        var ease = Md3DecelEase.Shared;
        var catDur = TimeSpan.FromMilliseconds(320);
        var subDur = TimeSpan.FromMilliseconds(350);
        var subDelay = TimeSpan.FromMilliseconds(32);

        double startCatX = viaTyping ? 0.0 : -14.0;
        double startCatY = viaTyping ? -12.0 : -4.0;

        Subpx.Begin(_catBody);
        Subpx.Begin(_subBody);

        _catPane.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        _catSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1.0, catDur) { EasingFunction = ease });
        _catSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1.0, catDur) { EasingFunction = ease });
        _catTr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(startCatX, 0.0, catDur) { EasingFunction = ease });
        var catY = new DoubleAnimation(startCatY, 0.0, catDur) { EasingFunction = ease };
        catY.Completed += (_, _) => { if (_animTok == tok && _logicalOpen) Subpx.End(_catBody); };
        _catTr.BeginAnimation(TranslateTransform.YProperty, catY);

        _subPane.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(260)) { BeginTime = subDelay, EasingFunction = ease });
        _subAnimSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1.0, subDur) { BeginTime = subDelay, EasingFunction = ease });
        _subAnimSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1.0, subDur) { BeginTime = subDelay, EasingFunction = ease });
        var subX = new DoubleAnimation(-18.0, 0.0, subDur) { BeginTime = subDelay, EasingFunction = ease };
        subX.Completed += (_, _) => { if (_animTok == tok && _logicalOpen) Subpx.End(_subBody); };
        _subAnimTr.BeginAnimation(TranslateTransform.XProperty, subX);
    }

    public void Hide(bool animate) => HideCore(animate, keepEditSession: false);

    private void HideCore(bool animate, bool keepEditSession)
    {
        if (!keepEditSession && _targetBox != null)
            _editingPctIdx[_targetBox] = -1;
        if (!_logicalOpen && !_pop.IsOpen) return;
        _logicalOpen = false;
        _openedByTyping = false;
        _filterPrefix = "";
        int tok = ++_animTok;

        if (!animate || !App.Inst.Config.AnimUi || !_owner.IsVisible)
        {
            _pop.IsOpen = false;
            ResetOpenTransforms();
            return;
        }

        _card.IsHitTestVisible = false;
        Subpx.Begin(_catBody);
        Subpx.Begin(_subBody);
        var ease = Md3DecelEase.Shared;
        var subDur = TimeSpan.FromMilliseconds(210);
        var catDur = TimeSpan.FromMilliseconds(230);

        _subPane.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(_subPane.Opacity, 0.0, TimeSpan.FromMilliseconds(190)) { EasingFunction = ease });
        _subAnimSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(_subAnimSc.ScaleX, 0.95, subDur) { EasingFunction = ease });
        _subAnimSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(_subAnimSc.ScaleY, 0.95, subDur) { EasingFunction = ease });
        _subAnimTr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(_subAnimTr.X, -14.0, subDur) { EasingFunction = ease });

        _catSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(_catSc.ScaleX, 0.95, catDur) { EasingFunction = ease });
        _catSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(_catSc.ScaleY, 0.95, catDur) { EasingFunction = ease });
        _catTr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(_catTr.X, _anchorIsCaret ? 0.0 : -12.0, catDur) { EasingFunction = ease });
        _catTr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(_catTr.Y, _anchorIsCaret ? -10.0 : -4.0, catDur) { EasingFunction = ease });

        var fade = new DoubleAnimation(_catPane.Opacity, 0.0, TimeSpan.FromMilliseconds(215)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (_animTok != tok || _logicalOpen) return;
            _pop.IsOpen = false;
            ResetOpenTransforms();
        };
        _catPane.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private void ClearOpenAnimations()
    {
        _catPane.BeginAnimation(UIElement.OpacityProperty, null);
        _catSc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _catSc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _catTr.BeginAnimation(TranslateTransform.XProperty, null);
        _catTr.BeginAnimation(TranslateTransform.YProperty, null);

        _subPane.BeginAnimation(UIElement.OpacityProperty, null);
        _subBody.BeginAnimation(UIElement.OpacityProperty, null);
        _subAnimSc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _subAnimSc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _subAnimTr.BeginAnimation(TranslateTransform.XProperty, null);
        _subAnimTr.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private void ResetOpenTransforms()
    {
        ClearOpenAnimations();
        _catPane.Opacity = 1.0;
        _catSc.ScaleX = 1.0; _catSc.ScaleY = 1.0;
        _catTr.X = 0.0; _catTr.Y = 0.0;

        _subPane.Opacity = 1.0;
        _subBody.Opacity = 1.0;
        _subAnimSc.ScaleX = 1.0; _subAnimSc.ScaleY = 1.0;
        _subAnimTr.X = 0.0; _subAnimTr.Y = 0.0;
        Subpx.End(_catBody);
        Subpx.End(_subBody);
        _card.IsHitTestVisible = true;
    }

    private void RebuildCategories()
    {
        _catStack.Children.Clear();
        var cats = _curCats;

        for (int i = 0; i < cats.Length; i++)
        {
            int idx = i;
            var cat = cats[i];

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lbl = new TextBlock
            {
                Text = L.S(cat.NameZh, cat.NameEn),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");

            var arrow = new TextBlock
            {
                Text = "\uE76C",
                FontFamily = (FontFamily) Application.Current.FindResource("FluentIcons"),
                FontSize = 10.5,
                Margin = new Thickness(14, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            arrow.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            Grid.SetColumn(arrow, 1);

            rowGrid.Children.Add(lbl);
            rowGrid.Children.Add(arrow);

            var bd = new Border
            {
                Height = 32,
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 0, 9, 0),
                Margin = new Thickness(0, 1, 0, 1),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Focusable = false,
                Child = rowGrid,
                Tag = (lbl, arrow)
            };

            bd.MouseEnter += (_, _) => SelectCategory(idx, animate: App.Inst.Config.AnimUi);
            bd.MouseLeftButtonDown += (_, e) => { SelectCategory(idx, animate: App.Inst.Config.AnimUi); e.Handled = true; };
            _catStack.Children.Add(bd);
        }
    }

    private void SelectCategory(int idx, bool animate)
    {
        var cats = _curCats;
        if (idx < 0 || idx >= cats.Length) return;
        if (idx == _activeCat) return;
        _activeCat = idx;

        for (int i = 0; i < _catStack.Children.Count; i++)
        {
            if (_catStack.Children[i] is not Border bd) continue;
            var (lbl, arrow) = ((TextBlock, TextBlock)) bd.Tag;
            if (i == idx)
            {
                lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
                arrow.SetResourceReference(TextBlock.ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
            }
            else
            {
                lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                arrow.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            }
        }

        double pillY = idx * CatRowStep;
        if (!animate)
        {
            _catPillTr.BeginAnimation(TranslateTransform.YProperty, null);
            _catPillTr.Y = pillY;

            _subOffsetTr.BeginAnimation(TranslateTransform.YProperty, null);
            _subOffsetTr.Y = pillY;
            RefreshSubTokens(idx);
            return;
        }

        // Glide active category pill + glide & unfold right expanded hint sub-window
        int catTok = ++_catAnimTok;
        double curPillY = _catPillTr.Y;
        double curSubY = _subOffsetTr.Y;
        _catPillTr.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(curPillY, pillY, TimeSpan.FromMilliseconds(300)) { EasingFunction = Md3EmphasizedEase.Shared });

        RefreshSubTokens(idx);
        Subpx.Begin(_subBody);

        var decel = Md3DecelEase.Shared;
        var subOff = new DoubleAnimation(curSubY, pillY, TimeSpan.FromMilliseconds(320)) { EasingFunction = decel };
        subOff.Completed += (_, _) => { if (_catAnimTok == catTok && _logicalOpen) Subpx.End(_subBody); };
        _subOffsetTr.BeginAnimation(TranslateTransform.YProperty, subOff);

        var unfoldDur = TimeSpan.FromMilliseconds(300);
        _subBody.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.32, 1.0, TimeSpan.FromMilliseconds(260)) { EasingFunction = decel });
        _subAnimSc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1.0, unfoldDur) { EasingFunction = decel });
        _subAnimSc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1.0, unfoldDur) { EasingFunction = decel });
        _subAnimTr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-14.0, 0.0, unfoldDur) { EasingFunction = decel });
    }

    private void RefreshSubTokens(int idx)
    {
        var cats = _curCats;
        if (idx < 0 || idx >= cats.Length) return;

        string wantPrefix = string.IsNullOrEmpty(_filterPrefix) ? "" : ("%" + _filterPrefix);
        _subStack.Children.Clear();

        foreach (var tk in cats[idx].Tokens)
        {
            string insert = tk.InsertText;
            bool prefixHit = wantPrefix.Length > 1 && tk.Token.StartsWith(wantPrefix, StringComparison.OrdinalIgnoreCase);

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 78 });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var codeTxt = new TextBlock
            {
                Text = tk.Token,
                FontFamily = new FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI"),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            codeTxt.SetResourceReference(TextBlock.ForegroundProperty,
                prefixHit ? "AccentTextFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");

            var descTxt = new TextBlock
            {
                Text = L.S(tk.DescZh, tk.DescEn),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            descTxt.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            Grid.SetColumn(descTxt, 1);

            row.Children.Add(codeTxt);
            row.Children.Add(descTxt);

            var hoverBg = new Border
            {
                CornerRadius = new CornerRadius(5),
                Opacity = prefixHit ? 0.55 : 0.0,
                IsHitTestVisible = false
            };
            hoverBg.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");

            var cell = new Grid { Margin = new Thickness(0, 1, 0, 1), Cursor = Cursors.Hand, Focusable = false };
            cell.Children.Add(hoverBg);
            row.Margin = new Thickness(10, 6, 12, 6);
            cell.Children.Add(row);

            double restOp = prefixHit ? 0.55 : 0.0;
            cell.MouseEnter += (_, _) => AnimateOpacity(hoverBg, 1.0, 130);
            cell.MouseLeave += (_, _) => AnimateOpacity(hoverBg, restOp, 150);
            cell.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                InsertToken(insert);
            };

            _subStack.Children.Add(cell);
        }
    }

    private static void AnimateOpacity(UIElement el, double to, int ms)
    {
        if (!App.Inst.Config.AnimUi)
        {
            el.BeginAnimation(UIElement.OpacityProperty, null);
            el.Opacity = to;
            return;
        }
        el.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)) { EasingFunction = Md3DecelEase.Shared });
    }

    private void InsertToken(string tokenText)
    {
        if (_targetBox == null) return;

        int replaceStart;
        int replaceLen;
        if (TryGetPercentPrefix(_targetBox, out int pctIdx, out _))
        {
            // User already typed '%' (or '%mo' prefix) -> replace from '%' to caret so we never produce '%%mo'
            replaceStart = pctIdx;
            replaceLen = Math.Clamp(_targetBox.CaretIndex - pctIdx, 0, _targetBox.Text.Length - pctIdx);
        }
        else
        {
            replaceStart = Math.Clamp(_targetBox.SelectionStart, 0, _targetBox.Text.Length);
            replaceLen = Math.Clamp(_targetBox.SelectionLength, 0, _targetBox.Text.Length - replaceStart);
        }

        string before = _targetBox.Text[..replaceStart];
        string after = _targetBox.Text[(replaceStart + replaceLen)..];

        _suppressTextWatch = true;
        try
        {
            _targetBox.Text = before + tokenText + after;
            _prevText[_targetBox] = _targetBox.Text;
            _editingPctIdx[_targetBox] = -1;
            _targetBox.Focus();
            _targetBox.CaretIndex = replaceStart + tokenText.Length;
        }
        finally
        {
            _suppressTextWatch = false;
        }

        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            Hide(animate: App.Inst.Config.AnimUi);
    }

    private void OnOwnerPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_logicalOpen) return;
        if (_anchorElem != null && _anchorElem.IsMouseOver) return;
        if (_card.IsMouseOver) return;
        Hide(animate: App.Inst.Config.AnimUi);
    }

    private void OnOwnerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_logicalOpen && e.Key == Key.Escape)
        {
            Hide(animate: App.Inst.Config.AnimUi);
            e.Handled = true;
        }
    }
}
