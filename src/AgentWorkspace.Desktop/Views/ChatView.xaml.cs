using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AgentWorkspace.Desktop.Controls;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Domain;

namespace AgentWorkspace.Desktop.Views;
public partial class ChatView : UserControl
{
    private enum AuraMode { None, Focused, Running, WaitingDecision, Error, Completed }
    private AuraMode _auraMode;
    private Window? _host;
    private bool _composing;
    private bool _atBottom = true;
    private bool _followQueued;
    private readonly FeedFollow _follow = new();
    private ChatPageViewModel? _subscribed;
    private enum DrawerPage { Closed, Members, Activity, Detail }
    private DrawerPage _drawerPage;
    private double _drawerTargetWidth;
    private int _drawerTransition;
    private Button? _returnFocus;
    private ScrollViewer? _feed;
    private MessageItemViewModel? _selectedInput;
    private bool _reasonExpanded;
    private string? _dismissedReason;
    private RadioButton? _pointerModeChoice;
    private bool MotionEnabled => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast && Shell?.State.Settings.ReduceMotion == false;
    public ChatView()
    {
        InitializeComponent();
        MessageList.PreviewMouseWheel += (_, e) => { if (e.Delta > 0 && _feed?.ScrollableHeight > 0) PauseFollow(); };
        MessageList.PreviewMouseDown += (_, _) => _follow.Stop();
        MessageList.PreviewKeyDown += (_, e) => { if (e.Key is Key.Up or Key.PageUp or Key.Home) PauseFollow(); };
        Operations.PointClicked += ShowActivity;
        Operations.AllClicked += button => ShowActivity(button, null);
        FeedArea.SizeChanged += (_, _) =>
        {
            bool narrow = FeedArea.ActualWidth < 350;
            // Keep the reading column centered but let the composer gain space with the sidebar.
            double inset = Math.Clamp((FeedArea.ActualWidth - 440) * 0.15, 16, 104);
            ComposerDock.Margin = new Thickness(inset, 6, inset, 16);
            // Keep room for the rail buttons even when the composer grows wider on narrow screens.
            double actionInset = Math.Max(inset - FeedArea.Margin.Left, InputRail.Width + 4);
            PendingActions.Margin = new Thickness(actionInset, 0, actionInset, 0);
            SyncBudgetVisibility();
            Grid.SetRow(Submit, narrow ? 1 : 0);
            Grid.SetColumn(Submit, narrow ? 0 : 3);
            Grid.SetColumnSpan(Submit, narrow ? 4 : 1);
            UpdateRails();
        };
        Composer.TextChanged += (_, _) => UpdateRails();
        PreviewKeyDown += Inspector_KeyDown;
        TextCompositionManager.AddPreviewTextInputStartHandler(Composer, (_, _) => _composing = true);
        TextCompositionManager.AddPreviewTextInputHandler(Composer, (_, _) => _composing = false);
        Loaded += (_, _) =>
        {
            if (DataContext is ChatPageViewModel page && _subscribed != page)
            {
                if (_subscribed is not null)
                {
                    _subscribed.Shell.Messages.CollectionChanged -= MessagesChanged;
                    _subscribed.Shell.PropertyChanged -= ShellPropertyChanged;
                    _subscribed.Shell.MessageLocated -= LocateMessage;
                }
                _subscribed = page;
                _host = Window.GetWindow(this);
                if (_host != null)
                {
                    _host.Activated += HostActivityChanged;
                    _host.Deactivated += HostActivityChanged;
                }
                InputPoints.ItemsSource = new ListCollectionView(page.Shell.Messages) { Filter = item => item is MessageItemViewModel { IsUser: true } };
                page.Shell.Messages.CollectionChanged += MessagesChanged;
                page.Shell.PropertyChanged += ShellPropertyChanged;
                page.Shell.MessageLocated += LocateMessage;
                SyncInspection();
                UpdateRails();
                SyncReasonVisibility();
                SyncBudgetVisibility();
                SyncPrismAura();
            }
        };
        Unloaded += (_, _) =>
        {
            StopPrismAura();
            if (_host != null)
            {
                _host.Activated -= HostActivityChanged;
                _host.Deactivated -= HostActivityChanged;
                _host = null;
            }
            if (_subscribed is not null)
            {
                _subscribed.Shell.Messages.CollectionChanged -= MessagesChanged;
                _subscribed.Shell.PropertyChanged -= ShellPropertyChanged;
                _subscribed.Shell.MessageLocated -= LocateMessage;
            }
            if (_selectedInput is not null) _selectedInput.IsAnchorSelected = false;
            _selectedInput = null;
            _follow.Stop(); WorkspaceScrolling.Stop(); _feed = null; _subscribed = null; InputPoints.ItemsSource = null;
        };
        SizeChanged += (_, _) =>
        {
            bool compact = ActualWidth < 580;
            HeaderMembers.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            CompactMembersIcon.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            if (_drawerPage != DrawerPage.Closed) LayoutDrawer(_drawerPage, false);
            Composer.MaxHeight = Math.Clamp(ActualHeight * 0.20, 52, 140);
            UpdateRails();
        };
    }
    private ShellViewModel? Shell => (DataContext as ChatPageViewModel)?.Shell;



    private void InputMode_Layout(object sender, RoutedEventArgs e) =>
        PlaceModeIndicator(DiscussionInputMode?.IsChecked == true, animate: false);

    private void InputMode_PointerUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not RadioButton { IsPressed: true, IsMouseOver: true } choice) return;
        _pointerModeChoice = choice;
        Dispatcher.BeginInvoke(() => _pointerModeChoice = null, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void InputMode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        bool animate = ReferenceEquals(_pointerModeChoice, sender) && MotionEnabled && IsVisible;
        _pointerModeChoice = null;
        PlaceModeIndicator(ReferenceEquals(sender, DiscussionInputMode), animate);
    }

    private void PlaceModeIndicator(bool discussion, bool animate)
    {
        double target = discussion ? TaskInputMode.ActualWidth : 0;
        double current = ModeIndicatorOffset.X;
        ModeIndicatorOffset.BeginAnimation(TranslateTransform.XProperty, null);
        ModeIndicatorOffset.X = target;
        if (!animate || Math.Abs(current - target) < .25) return;
        ModeIndicatorOffset.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        });
    }

    private void UpdateRails() => PrepareMessageWidthChange(0);

    // Change rail visibility in the same layout pass as the drawer width.
    internal void PrepareMessageWidthChange(double widthDelta) =>
        InputRail.Visibility = FeedArea.ActualWidth + widthDelta >= 900 && InputPoints.HasItems
            ? Visibility.Visible : Visibility.Collapsed;

    private void SyncBudgetVisibility() =>
        BudgetVialArea.Visibility = FeedArea.ActualWidth >= 460 && Shell?.HasRun == true
            ? Visibility.Visible : Visibility.Collapsed;

    private void Composer_FocusChanged(object sender, KeyboardFocusChangedEventArgs e) => SyncPrismAura();

    private void HostActivityChanged(object? sender, EventArgs e) => SyncPrismAura();

    private void SyncPrismAura()
    {
        if (!IsLoaded || !MotionEnabled || Window.GetWindow(this) is { IsActive: false })
        {
            StopPrismAura();
            return;
        }

        var status = Shell?.ActiveRun?.Status;
        bool hasDecision = Shell?.HasDecision == true || Shell?.ToolApproval is not null || status == RunStatus.WaitingInput;
        bool running = status is RunStatus.Running or RunStatus.Pausing;
        var next = hasDecision ? AuraMode.WaitingDecision
            : status is RunStatus.Failed or RunStatus.Interrupted ? AuraMode.Error
            : running ? AuraMode.Running
            : status == RunStatus.Completed && _auraMode == AuraMode.Running ? AuraMode.Completed
            : Composer.IsKeyboardFocusWithin ? AuraMode.Focused
            : AuraMode.None;

        if (next == _auraMode) return;
        StopPrismAura(resetField: false);
        _auraMode = next;
        var sine = new SineEase { EasingMode = EasingMode.EaseInOut };

        if (next == AuraMode.Running)
        {
            AuraStopLeft.Color = Color.FromArgb(0x5A, 0x3B, 0x82, 0xF6);
            AuraStopCenter.Color = Color.FromArgb(0x64, 0x8B, 0x5C, 0xF6);
            AuraStopRight.Color = Color.FromArgb(0x52, 0x06, 0xB6, 0xD4);
            RimStopA.Color = Color.FromArgb(0xCC, 0x25, 0x63, 0xEB);
            RimStopB.Color = Color.FromArgb(0xBF, 0x06, 0xB6, 0xD4);
            RunStripStopPrimary.Color = Color.FromRgb(0x25, 0x63, 0xEB);
            RunStripStopSecondary.Color = Color.FromRgb(0x8B, 0x5C, 0xF6);

            ComposerAuraGlow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.38, 0.78, TimeSpan.FromSeconds(2.4))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = sine
            });
            ComposerAuraScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1.04, TimeSpan.FromSeconds(2.4))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = sine
            });
            ComposerRimSheen.BeginAnimation(OpacityProperty, new DoubleAnimation(0.85, TimeSpan.FromMilliseconds(260)));
            ComposerRimAngle.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(4.6))
            {
                RepeatBehavior = RepeatBehavior.Forever
            });
            RunAuraStrip.BeginAnimation(OpacityProperty, new DoubleAnimation(0.95, TimeSpan.FromMilliseconds(240)));
            RunStripSweep.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-0.55, 0.55, TimeSpan.FromSeconds(2.1))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = sine
            });
        }
        else if (next == AuraMode.WaitingDecision)
        {
            AuraStopLeft.Color = Color.FromArgb(0x54, 0xF5, 0x9E, 0x0B);
            AuraStopCenter.Color = Color.FromArgb(0x62, 0xD9, 0x77, 0x06);
            AuraStopRight.Color = Color.FromArgb(0x48, 0xFB, 0xBF, 0x24);
            RimStopA.Color = Color.FromArgb(0xCC, 0xF5, 0x9E, 0x0B);
            RimStopB.Color = Color.FromArgb(0xB8, 0xFB, 0xBF, 0x24);
            RunStripStopPrimary.Color = Color.FromRgb(0xF5, 0x9E, 0x0B);
            RunStripStopSecondary.Color = Color.FromRgb(0xD9, 0x77, 0x06);

            ComposerAuraGlow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.32, 0.68, TimeSpan.FromSeconds(2.0))
            {
                AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = sine
            });
            ComposerRimSheen.BeginAnimation(OpacityProperty, new DoubleAnimation(0.75, TimeSpan.FromMilliseconds(260)));
            RunAuraStrip.BeginAnimation(OpacityProperty, new DoubleAnimation(0.85, TimeSpan.FromMilliseconds(240)));
            RunStripSweep.X = 0;
        }
        else if (next is AuraMode.Error or AuraMode.Completed)
        {
            var tone = next == AuraMode.Error ? "DangerText" : "SuccessText";
            if (TryFindResource(tone) is SolidColorBrush color)
                RunStripStopPrimary.Color = RunStripStopSecondary.Color = color.Color;
            RunStripSweep.X = 0;
            RunAuraStrip.BeginAnimation(OpacityProperty, new DoubleAnimation(0.85,
                next == AuraMode.Error ? 0.55 : 0, TimeSpan.FromMilliseconds(850)));
        }
        else if (next == AuraMode.Focused)
        {
            AuraStopLeft.Color = Color.FromArgb(0x38, 0x3B, 0x82, 0xF6);
            AuraStopCenter.Color = Color.FromArgb(0x3E, 0x63, 0x66, 0xF1);
            AuraStopRight.Color = Color.FromArgb(0x32, 0x06, 0xB6, 0xD4);
            ComposerAuraGlow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.32, TimeSpan.FromMilliseconds(220)));
            ComposerRimSheen.Opacity = 0;
            RunAuraStrip.Opacity = 0;
        }
    }

    private void StopPrismAura(bool resetField = true)
    {
        if (resetField) _auraMode = AuraMode.None;
        ComposerAuraGlow.BeginAnimation(OpacityProperty, null);
        ComposerAuraScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ComposerRimSheen.BeginAnimation(OpacityProperty, null);
        ComposerRimAngle.BeginAnimation(RotateTransform.AngleProperty, null);
        RunAuraStrip.BeginAnimation(OpacityProperty, null);
        RunStripSweep.BeginAnimation(TranslateTransform.XProperty, null);
        ComposerAuraGlow.Opacity = 0;
        ComposerRimSheen.Opacity = 0;
        RunAuraStrip.Opacity = 0;
        ComposerAuraScale.ScaleX = 1;
    }

    private void ShellPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.Inspection)) SyncInspection();
        if (e.PropertyName is nameof(ShellViewModel.HasRun) or nameof(ShellViewModel.ActiveRun) or nameof(ShellViewModel.SelectedGroup))
            SyncBudgetVisibility();
        if (e.PropertyName is nameof(ShellViewModel.ActiveRun) or nameof(ShellViewModel.Monitor) or nameof(ShellViewModel.HasDecision) or
            nameof(ShellViewModel.ToolApproval) or nameof(ShellViewModel.State) or nameof(ShellViewModel.SelectedGroup))
            SyncPrismAura();
        if (e.PropertyName is nameof(ShellViewModel.RunReason) or nameof(ShellViewModel.ShowRunReason) or nameof(ShellViewModel.SelectedGroup))
        {
            if (e.PropertyName == nameof(ShellViewModel.RunReason) && Shell?.RunReason != _dismissedReason)
            {
                _dismissedReason = null;
                _reasonExpanded = false;
            }
            if (e.PropertyName == nameof(ShellViewModel.SelectedGroup))
            {
                _dismissedReason = null;
                _reasonExpanded = false;
            }
            SyncReasonVisibility();
        }
    }

    private void SyncInspection()
    {
        if (Shell is not { Inspection: { } request } shell)
        {
            if (_drawerPage == DrawerPage.Detail) CloseDrawer(false);
            return;
        }
        if (request.Member is null && DetailContent.Content is GroupSearchPanel current && ReferenceEquals(DetailContent.Tag, request))
        {
            current.FocusQuery();
            return;
        }
        var opener = request.Review is not null ? WorkflowDecisionButton
            : Keyboard.FocusedElement as Button ?? (request.RunId is not null && DeliveryDetailsButton.IsVisible ? DeliveryDetailsButton : MoreButton);
        ShowDrawer(DrawerPage.Detail, opener);
        DetailContent.Tag = request;
        if (request.RunId is not null)
        {
            DetailTitle.Text = "任务详情与交付";
            DetailContent.Content = new TaskDeliveryPanel(shell, request, message =>
            {
                if (ActualWidth < 600) CloseDrawer();
                LocateMessage(message);
            });
            CloseDetails.Focus();
            return;
        }
        if (request.Review is { } review)
        {
            DetailTitle.Text = review.IsPlan ? "选择方案" : "处理审查意见";
            DetailContent.Content = new WorkflowDecisionPanel(review,
                (action, option, feedback) => shell.SubmitReviewAsync(request, action, option, feedback));
            return;
        }
        if (request.Files)
        {
            DetailTitle.Text = "群文件位置";
            DetailContent.Content = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new GroupFilesDrawer { Shell = shell, Group = request.Group }
            };
            return;
        }
        DetailTitle.Text = request.Member is null ? "搜索群消息" : "成员子对话";
        DetailContent.Content = request.Member is { } member
            ? new MemberTranscriptPanel(member.Name, request.Group.Name, before => shell.ReadTranscriptAsync(request, before),
                () => shell.ReadLiveTranscript(request), () => shell.State.Revision)
            : new GroupSearchPanel(shell, request, LocateMessage);
    }

    private void SyncReasonVisibility()
    {
        if (Shell is null) return;
        bool visible = Shell.ShowRunReason && !string.IsNullOrWhiteSpace(Shell.RunReason) && Shell.RunReason != _dismissedReason;
        ReasonContainer.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ReasonCollapsed.Visibility = _reasonExpanded ? Visibility.Collapsed : Visibility.Visible;
        ReasonExpanded.Visibility = _reasonExpanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleReason_Click(object sender, RoutedEventArgs e)
    {
        _reasonExpanded = !_reasonExpanded;
        SyncReasonVisibility();
    }

    private void CloseReason_Click(object sender, RoutedEventArgs e)
    {
        _dismissedReason = Shell?.RunReason;
        _reasonExpanded = false;
        SyncReasonVisibility();
    }

    private async void CopyReason_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Shell?.RunReason)) return;
        Clipboard.SetText(Shell.RunReason);
        CopyReasonBtn.Content = "已复制 ✓";
        await Task.Delay(1500);
        if (IsLoaded) CopyReasonBtn.Content = "复制";
    }

    private void InputPoint_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: MessageItemViewModel message }) LocateMessage(message);
    }

    private void LocateMessage(MessageItemViewModel message)
    {
        if (_selectedInput is not null) _selectedInput.IsAnchorSelected = false;
        _selectedInput = message; message.IsAnchorSelected = true;
        WorkspaceScrolling.Stop(); PauseFollow();
        MessageList.ScrollIntoView(message);
        MessageList.UpdateLayout();
        _feed ??= FindScrollViewer(MessageList);
        if (_feed is not null && MessageList.ItemContainerGenerator.ContainerFromItem(message) is ListBoxItem row)
            _feed.ScrollToVerticalOffset(_feed.VerticalOffset + row.TranslatePoint(new Point(), _feed).Y);
    }
    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        if (element is ScrollViewer viewer) return viewer;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(element, i)) is { } child) return child;
        return null;
    }
    public void ScrollToMessage(int index)
    {
        PauseFollow();
        if (MessageList.Items.Count > 0) MessageList.ScrollIntoView(MessageList.Items[Math.Clamp(index, 0, MessageList.Items.Count - 1)]);
    }
    private void Composer_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || _composing || e.ImeProcessedKey != Key.None) return;
        if (Shell?.SendCommand.CanExecute(null) == true) { e.Handled = true; Shell.SendCommand.Execute(null); }
    }
    private void PauseFollow()
    {
        _follow.Stop();
        _atBottom = false;
    }
    private void MessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        { _follow.Stop(); WorkspaceScrolling.Stop(); _selectedInput = null; _atBottom = true; if (_drawerPage == DrawerPage.Activity) CloseDrawer(false); }
        UpdateRails();
        if (!_atBottom || _followQueued || e.Action is not NotifyCollectionChangedAction.Add) return;
        _followQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _followQueued = false;
            if (!_atBottom || !IsLoaded || MessageList.Items.Count == 0) return;
            if (_feed == null || _feed.ScrollableHeight <= 0)
                MessageList.ScrollIntoView(MessageList.Items[^1]);
            else _follow.Track(_feed, MotionEnabled);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
    private void Messages_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _feed ??= FindScrollViewer(MessageList);
        if (_feed is null || e.OriginalSource != _feed) return;
        bool nearEnd = _feed.ScrollableHeight - e.VerticalOffset <= 3;
        if (Math.Abs(e.ExtentHeightChange) < 0.1)
        {
            if (!_follow.Active) _atBottom = nearEnd;
        }
        else if (_atBottom && e.ExtentHeightChange > 0)
            _follow.Track(_feed, MotionEnabled);
    }
    private void CodexQuota_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && Shell is { } shell) _ = shell.ExternalAgents.UpdateQuotaAsync();
    }

    private void Members_Click(object sender, RoutedEventArgs e)
    {
        if (_drawerPage == DrawerPage.Members) CloseDrawer();
        else
        {
            ShowDrawer(DrawerPage.Members, MembersButton);
            CloseMembers.Focus();
        }
    }

    internal void OpenMembersAndAuraForCapture(bool runningAura)
    {
        ShowDrawer(DrawerPage.Members, MembersButton);
        if (Shell?.Members.Count > 2) Shell.SelectedMember = Shell.Members[2];
        if (runningAura)
        {
            _auraMode = AuraMode.None;
            AuraStopLeft.Color = Color.FromArgb(0x5A, 0x3B, 0x82, 0xF6);
            AuraStopCenter.Color = Color.FromArgb(0x64, 0x8B, 0x5C, 0xF6);
            AuraStopRight.Color = Color.FromArgb(0x52, 0x06, 0xB6, 0xD4);
            ComposerAuraGlow.Opacity = 0.72;
            ComposerRimSheen.Opacity = 0.88;
            RunAuraStrip.Opacity = 0.95;
        }
    }

    private void ShowDrawer(DrawerPage page, Button opener)
    {
        bool switchPage = _drawerPage != DrawerPage.Closed && _drawerPage != page;
        _returnFocus = opener;
        _drawerPage = page;
        if (page != DrawerPage.Detail) ClearInspection();
        DetailPanel.Visibility = page == DrawerPage.Detail ? Visibility.Visible : Visibility.Collapsed;
        Inspector.Visibility = page == DrawerPage.Members ? Visibility.Visible : Visibility.Collapsed;
        ActivityPanel.Visibility = page == DrawerPage.Activity ? Visibility.Visible : Visibility.Collapsed;
        Drawer.IsHitTestVisible = true;
        Drawer.Visibility = Visibility.Visible;
        LayoutDrawer(page, MotionEnabled);
        var body = page switch { DrawerPage.Members => Inspector, DrawerPage.Detail => DetailPanel, _ => ActivityPanel };
        body.BeginAnimation(OpacityProperty, switchPage && MotionEnabled ? DrawerMotion.Fade(.35, 1) : null);
    }

    private void ShowActivity(Button opener, ActivityPoint? point)
    {
        ShowDrawer(DrawerPage.Activity, opener);
        Entries.SelectedItem = point;
        if (point is not null) Entries.ScrollIntoView(point);
        Dismiss.Focus();
    }

    private void LayoutDrawer(DrawerPage page, bool animate)
    {
        bool overlay = ActualWidth < 600;
        bool fullHeight = ActualWidth >= 850;
        Grid.SetRow(Drawer, fullHeight ? 0 : 1);
        Grid.SetRowSpan(Drawer, fullHeight ? 4 : overlay ? 2 : 3);
        const double preferred = 352;
        double width = Math.Min(preferred, Math.Max(0, ActualWidth * (overlay ? .85 : .42)));
        var panel = page switch { DrawerPage.Members => Inspector, DrawerPage.Detail => DetailPanel, _ => ActivityPanel };
        SetHeaderLane(fullHeight ? width : 0, animate);
        panel.Width = width;
        panel.HorizontalAlignment = HorizontalAlignment.Left;
        PresentDrawer(width, overlay ? 0 : width, animate);
    }

    private void CloseDrawer_Click(object sender, RoutedEventArgs e) => CloseDrawer();
    private void CloseDrawer(bool restoreFocus = true, bool animate = true)
    {
        if (_drawerPage == DrawerPage.Closed) return;
        var fallback = _drawerPage == DrawerPage.Activity && Operations.AllButton.IsVisible ? Operations.AllButton : MembersButton;
        _drawerPage = DrawerPage.Closed;
        ClearInspection(clearContent: false);
        Drawer.IsHitTestVisible = false;
        if (restoreFocus) (_returnFocus is { IsVisible: true } ? _returnFocus : fallback).Focus();
        _returnFocus = null;
        PresentDrawer(0, 0, animate && MotionEnabled);
    }

    private void ClearInspection(bool clearContent = true)
    {
        if (clearContent)
        {
            DetailContent.Content = null;
            DetailContent.Tag = null;
        }
        if (Shell is { Inspection: not null } shell) shell.Inspection = null;
    }

    private double _headerLane;

    private void SetHeaderLane(double width, bool animate)
    {
        if (_headerLane == width && animate) return;
        Shift(HeaderShift, width - _headerLane, animate);
        _headerLane = width;
        Grid.SetColumnSpan(ChatHeader, width > 0 ? 1 : 2);
    }

    private static void Shift(TranslateTransform transform, double delta, bool animate)
    {
        // Read the in-flight offset before replacing its clock, including on a rapid reversal.
        double from = transform.X + delta;
        transform.BeginAnimation(TranslateTransform.XProperty,
            animate && Math.Abs(from) > .5 ? DrawerMotion.Slide(from, 0) : null);
    }

    private void PresentDrawer(double width, double reserved, bool animate)
    {
        bool closing = width == 0;
        if (width == _drawerTargetWidth && DrawerLane.Width.Value == reserved) return;
        var from = Drawer.Width == 0 ? width : DrawerOffset.X;
        var to = closing ? Drawer.Width : 0;
        var transition = ++_drawerTransition;
        _drawerTargetWidth = width;
        if (closing) SetHeaderLane(0, animate);
        double delta = reserved - DrawerLane.Width.Value;
        PrepareMessageWidthChange(-delta);
        // Reflow once. Move the old centre into the new layout using the drawer's easing curve.
        Shift(FeedShift, delta / 2, animate);
        Shift(ComposerShift, delta / 2, animate);
        Shift(RunShift, delta / 2, animate);
        DrawerLane.Width = new GridLength(reserved);
        DrawerOffset.BeginAnimation(TranslateTransform.XProperty, null);
        DrawerOffset.X = to;
        if (!closing) Drawer.Width = width;
        void Finish()
        {
            if (transition != _drawerTransition || _drawerPage != DrawerPage.Closed) return;
            Drawer.Visibility = Visibility.Collapsed;
            Drawer.Width = 0;
            DetailContent.Content = null;
            DetailContent.Tag = null;
        }
        if (!animate)
        {
            if (closing) Finish();
            return;
        }
        var slide = DrawerMotion.Slide(from, to);
        if (closing) slide.Completed += (_, _) => Finish();
        DrawerOffset.BeginAnimation(TranslateTransform.XProperty, slide);
    }
    private void Inspector_KeyDown(object sender, KeyEventArgs e)
    {
        if (!_composing && Keyboard.Modifiers == ModifierKeys.Alt && e.SystemKey is Key.Up or Key.Down)
        {
            var userTurns = Shell?.Messages.Where(m => m.IsUser).ToList();
            if (userTurns is { Count: > 0 })
            {
                int currentIdx = _selectedInput is not null ? userTurns.IndexOf(_selectedInput) : -1;
                int nextIdx = e.SystemKey == Key.Up
                    ? (currentIdx <= 0 ? userTurns.Count - 1 : currentIdx - 1)
                    : (currentIdx < 0 || currentIdx >= userTurns.Count - 1 ? 0 : currentIdx + 1);
                LocateMessage(userTurns[nextIdx]);
                e.Handled = true;
                return;
            }
        }
        if (e.Key != Key.Escape || _drawerPage == DrawerPage.Closed || _composing) return;
        CloseDrawer(); e.Handled = true;
    }
    private void Mention_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        foreach (var member in Shell?.Members ?? [])
        {
            var item = new MenuItem { Header = member.Name };
            item.Click += (_, _) => { Shell?.MentionCommand.Execute(member); Composer.Focus(); };
            menu.Items.Add(item);
        }
        menu.PlacementTarget = (Button)sender; menu.IsOpen = true;
    }
    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var actions = new (string Label, ICommand? Command)[]
        {
            ("群组与成员", Shell?.EditGroupCommand),
            ("更换群头像…", Shell?.ChangeGroupAvatarCommand),
            ("打开工作目录", Shell?.HasSharedFolder == true ? Shell.OpenSharedFolderCommand : null),
            ("搜索群消息…", Shell?.SearchCommand),
            ("查看群文件位置…", Shell?.OpenGroupFilesCommand),
            ("停止本轮协作", Shell?.StopCommand),
            ("归档群组…", Shell?.ArchiveGroupCommand),
            ("删除群组…", Shell?.TrashGroupCommand)
        };
        foreach (var (label, command) in actions)
            if (command is not null) menu.Items.Add(new MenuItem { Header = label, Command = command });
        if (Shell is { HasTraceArtifact: true } shell)
            menu.Items.Insert(3, new MenuItem { Header = "打开操作记录", Command = shell.OpenArtifactCommand, CommandParameter = shell.ActiveRun?.TraceArtifactId });
        if (Shell is { HasTraceCopyWarning: true } copyShell)
            menu.Items.Insert(4, new MenuItem { Header = "重写日志副本", Command = copyShell.RewriteTraceCopyCommand });
        menu.PlacementTarget = (Button)sender; menu.IsOpen = true;
    }
}
