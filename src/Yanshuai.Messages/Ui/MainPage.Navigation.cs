using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using Yanshuai.Messages.Core;
using Yanshuai.Messages.Ui.Pages;

namespace Yanshuai.Messages.Ui
{
    public sealed partial class MainPage
    {
        private string _translationOverlay = "";
        private string _translationLanguage = "";

        private void ApplyChatAppearance()
        {
            var chat = _services.Chat;
            var appearance = chat.Conversation != null && chat.Conversation.AppearanceOverride != null
                ? chat.Conversation.AppearanceOverride : chat.Profile != null ? chat.Profile.Appearance : _services.Workspace.Settings.DefaultAppearance;
            ChatView.Background = FindBrush("BgBrush");
            ChatBackgroundImage.SourcePath = "";
            ChatBackgroundImage.Opacity = Math.Max(0, Math.Min(100, appearance.BackgroundOpacity)) / 100.0;
            if (appearance.BackgroundType == "solid") {
                var color = ThemeHelper.ParseHex(appearance.BackgroundValue);
                if (color.A > 0) { color.A = (byte)(255 * ChatBackgroundImage.Opacity); ChatView.Background = new SolidColorBrush(color); }
            } else if (appearance.BackgroundType == "image" && !string.IsNullOrWhiteSpace(appearance.BackgroundValue)) {
                ChatBackgroundImage.SourcePath = appearance.BackgroundValue;
            }
        }

        private List<Attachment> _pendingAttachments = new List<Attachment>();
        private readonly Dictionary<string, PendingTurn> _composerDrafts = new Dictionary<string, PendingTurn>();
        private string _composerConversationId = "";

        private void BindComposer(Conversation conversation)
        {
            string id = conversation?.Id ?? "";
            if (_composerConversationId == id) return;
            if (_composerConversationId.Length > 0)
            {
                if (!string.IsNullOrEmpty(ComposerBox.Text) || _pendingAttachments.Count > 0)
                    _composerDrafts[_composerConversationId] = new PendingTurn { Text = ComposerBox.Text, Attachments = _pendingAttachments };
                else _composerDrafts.Remove(_composerConversationId);
            }

            _composerConversationId = id;
            PendingTurn draft;
            if (_composerDrafts.TryGetValue(id, out draft))
            {
                ComposerBox.Text = draft.Text;
                _pendingAttachments = (List<Attachment>)draft.Attachments;
                _composerDrafts.Remove(id);
            }
            else
            {
                ComposerBox.Text = "";
                _pendingAttachments = new List<Attachment>();
            }
            RefreshAttachmentHint();
        }
        private readonly List<StepRecord> _liveSteps = new List<StepRecord>();
        private PageContext _detailContext;
        private DispatcherTimer _streamTimer;
        private bool _streamDirty;

        private bool _startupApplied;
        private async Task RestoreStartupAsync()
        {
            if (_startupApplied) return; _startupApplied = true;
            var settings = _services.Workspace.Settings;
            if (!settings.OnboardingComplete && _services.Workspace.Profiles.Count == 0 && _services.Workspace.ApiProfiles.Items.Count == 0) {
                OpenDetails<OnboardingPage>(); return;
            }
            if (settings.StartupBehavior == "new") { OpenDetails<NewConversationPage>(); return; }
            if (settings.StartupBehavior == "last") {
                var p = _services.Workspace.FindProfile(settings.LastProfileId);
                if (p != null) {
                    var c = await _services.Workspace.LoadConversationAsync(p.Slug, settings.LastConversationId);
                    if (c != null) await OpenChatFromPageAsync(p, c);
                }
            }
        }

        private string _profileFilter = "";
        private int _listGeneration;
        private void RefreshProfileFilters()
        {
            if (!string.IsNullOrEmpty(_profileFilter) && !_services.Workspace.Profiles.Any(x => x.Id == _profileFilter)) _profileFilter = "";
            ProfileFilterPanel.Children.Clear();
            var all = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("", "全部") };
            foreach (var profile in _services.Workspace.Profiles) all.Add(new KeyValuePair<string, string>(profile.Id, profile.Name));
            var avatars = new Dictionary<string, string>();
            foreach (var profile in _services.Workspace.Profiles) if (!string.IsNullOrEmpty(profile.Id)) avatars[profile.Id] = profile.Avatar;
            foreach (var entry in all) {
                var id = entry.Key;
                string avatar;
                avatars.TryGetValue(id, out avatar);
                var button = new Button {
                    Content = BuildFilterAvatar(id, entry.Value, avatar, _profileFilter == id),
                    Style = FindStyle("BareButton"),
                    Margin = new Thickness(0, 0, 6, 0)
                };
                AutomationProperties.SetName(button, entry.Value);
                button.Click += async delegate { _profileFilter = id; RefreshProfileFilters(); await RefreshConversationsAsync(); };
                ProfileFilterPanel.Children.Add(button);
            }
        }

        // 设计稿 home / home-filtered：48 圆形头像 + 12px 名字；选中项外圈 2px 强调色、与头像间隔 2px。
        private static UIElement BuildFilterAvatar(string id, string name, string avatarPath, bool selected)
        {
            var holder = new Grid { Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Center };
            holder.Children.Add(new Ellipse {
                Stroke = FindBrush("AccentBrush"), StrokeThickness = 2,
                Visibility = selected ? Visibility.Visible : Visibility.Collapsed });

            var face = new Grid { Width = 48, Height = 48, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            bool all = string.IsNullOrEmpty(id);
            face.Children.Add(new Ellipse { Fill = FindBrush(all ? "ChromeMidBrush" : "AccentSoftBrush") });
            if (!all && !string.IsNullOrEmpty(avatarPath)) {
                face.Children.Add(new WorkspaceImage { SourcePath = avatarPath, Stretch = Stretch.UniformToFill, Circular = true });
            } else {
                var initial = all ? "\uE8FD" : (string.IsNullOrEmpty(name) ? "言" : name.Substring(0, 1));
                var glyph = new TextBlock {
                    Text = initial, FontSize = all ? 18 : 20, Foreground = FindBrush("TextBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                if (all) glyph.FontFamily = new FontFamily("Segoe MDL2 Assets");
                else glyph.FontWeight = Windows.UI.Text.FontWeights.SemiLight;
                face.Children.Add(glyph);
            }
            holder.Children.Add(face);

            var stack = new StackPanel { Width = 60 };
            stack.Children.Add(holder);
            stack.Children.Add(new TextBlock {
                Text = name ?? "", FontSize = 12, Margin = new Thickness(0, 4, 0, 0),
                Foreground = FindBrush(selected ? "TextBrush" : "MidBrush"),
                TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Stretch });
            return stack;
        }

        private void BindAttachmentNavigation()
        {
            AttachmentStrip.OpenAttachment = delegate (Attachment attachment) {
                var path = attachment.Path;
                if (!path.StartsWith(_services.Chat.ProfileSlug + "/", StringComparison.Ordinal)) path = _services.Chat.ProfileSlug + "/" + path;
                OpenDetails<FilePreviewPage>(null, null, path);
            };
        }

        private void OpenDetails<T>(Profile profile = null, string section = null, object item = null) where T : Page
        {
            _detailContext = new PageContext {
                Services = _services, Profile = profile ?? _services.Chat.Profile,
                Conversation = ChatView.Visibility == Visibility.Visible ? _services.Chat.Conversation : null,
                Section = section, Item = item, Close = CloseDetails,
                IsRunning = delegate { return _sending; },
                OpenChat = OpenChatFromPageAsync,
                SwitchServices = delegate (Platform.AppServices replacement) { _services.Shutdown(); Frame.Navigate(typeof(MainPage), replacement); Frame.BackStack.Clear(); Frame.ForwardStack.Clear(); return Task.CompletedTask; },
                AddAttachment = delegate (Attachment attachment) {
                    if (_pendingAttachments.Count >= Limits.MaxAttachments) throw new InvalidOperationException("附件数量达到上限。");
                    _pendingAttachments.Add(attachment); RefreshAttachmentHint();
                }
            };
            AttachmentStrip.OpenAttachment = delegate (Attachment attachment) { var path = attachment.Path; if (!path.StartsWith(_services.Chat.ProfileSlug + "/", StringComparison.Ordinal)) path = _services.Chat.ProfileSlug + "/" + path; OpenDetails<FilePreviewPage>(null, null, path); };
            // Reuse the current route for children (for example files -> preview).
            // A fresh overlay must discard the previous route before Navigate adds its entry.
            bool nested = DetailFrame.Visibility == Visibility.Visible;
            if (!nested) { DetailFrame.Content = null; DetailFrame.BackStack.Clear(); DetailFrame.ForwardStack.Clear(); }
            DetailFrame.Navigate(typeof(T), _detailContext);
            if (!nested) DetailFrame.BackStack.Clear();
            DetailFrame.Visibility = Visibility.Visible;
        }

        private async void CloseDetails()
        {
            DetailFrame.Visibility = Visibility.Collapsed;
            DetailFrame.Content = null; DetailFrame.BackStack.Clear(); DetailFrame.ForwardStack.Clear();
            try {
                ApplyTheme();
                await RefreshProfilesAsync(); await RefreshConversationsAsync(); RefreshMePanel(); UpdateHomeSubtitle();
                if (ChatView.Visibility == Visibility.Visible && !_sending) {
                    var active = _services.Chat.Conversation;
                    var p = active != null ? _services.Workspace.FindProfile(active.ProfileId) : null;
                    if (p == null) CloseChat();
                    else if (_services.Chat.IsDraft) { await RenderAsync(); }
                    else if (!await _services.Files.ExistsAsync(WorkspaceLayout.ConversationFile(p.Slug, active.Id))) CloseChat();
                    else {
                        await _services.OpenProfileAsync(p);
                        await _services.Chat.OpenConversationAsync(await _services.Workspace.LoadConversationAsync(p.Slug, active.Id));
                        await RenderAsync();
                    }
                }
                if (ChatView.Visibility == Visibility.Visible) RestoreSuggestions();
            } catch (Exception ex) { App.WriteCrashLog("DETAIL_CLOSE", ex); await ShowSimpleMessageAsync("刷新失败：" + ex.Message); }
        }

        private async Task OpenChatFromPageAsync(Profile profile, Conversation conversation)
        {
            if (_sending) throw new InvalidOperationException("请先等当前会话完成。");
            if (profile == null || conversation == null) throw new InvalidOperationException("会话已不存在。");
            string highlight = _detailContext != null ? _detailContext.HighlightMessageId : "";
            if (_detailContext != null) _detailContext.HighlightMessageId = "";
            DetailFrame.Visibility = Visibility.Collapsed; DetailFrame.Content = null; DetailFrame.BackStack.Clear(); DetailFrame.ForwardStack.Clear();
            await _services.OpenProfileAsync(profile); await _services.Chat.OpenConversationAsync(conversation);
            await ShowChatAsync();
            if (!string.IsNullOrEmpty(highlight)) await HighlightMessageAsync(highlight);
            if (_services.Chat.IsDraft) return;
            _services.Workspace.Settings.LastProfileId = profile.Id;
            _services.Workspace.Settings.LastConversationId = conversation.Id;
            await _services.Workspace.SaveSettingsAsync();
        }

        private async Task HighlightMessageAsync(string messageId)
        {
            var conversation = _services.Chat.Conversation;
            if (conversation == null || string.IsNullOrEmpty(messageId)) return;
            var projected = TimelineProjector.Project(conversation, false, _liveSteps);
            int index = projected.FindIndex(row => row.Source != null && row.Source.MessageId == messageId);
            if (index < 0) return;
            _historyLimit = Math.Max(_historyLimit, projected.Count - index + 5);
            _followTail = false;
            await RenderAsync();
            var target = _rows.FirstOrDefault(vm => vm.Row.Source != null && vm.Row.Source.MessageId == messageId);
            if (target != null) TimelineList.ScrollIntoView(target);
        }

        private void PageLink_Click(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            string route = element != null ? element.Tag as string : "";
            switch (route) {
                case "general": OpenDetails<SettingsPage>(); break;
                case "mega": OpenDetails<MegaAccountPage>(); break;
                case "models": OpenDetails<ModelRolesPage>(); break;
                case "speech": OpenDetails<SettingsPage>(null, "speech"); break;
                case "appearance": OpenDetails<AppearancePage>(null, "theme"); break;
                case "typography": OpenDetails<SettingsPage>(null, "typography"); break;
                case "user-personas": OpenDetails<ResourcesPage>(null, "user-personas"); break;
                case "lorebooks": OpenDetails<ResourcesPage>(null, "lorebooks"); break;
                case "injections": OpenDetails<ResourcesPage>(null, "injections"); break;
                case "tools": OpenDetails<ToolsPage>(); break;
                case "mcp": OpenDetails<ExtensionsPage>(null, "mcp"); break;
                case "skills": OpenDetails<ExtensionsPage>(null, "skills"); break;
                case "packages": OpenDetails<PackagesPage>(); break;
                case "regex": OpenDetails<ContentRulesPage>(null, "regex"); break;
                case "trash": OpenDetails<TrashPage>(); break;
                case "data": OpenDetails<DataPage>(); break;
                case "workspace": OpenDetails<SettingsPage>(null, "workspace"); break;
                case "folders": OpenDetails<FolderAccessPage>(); break;
                case "archived": OpenDetails<ConversationsPage>(null, "archived"); break;
                case "manage": OpenDetails<ConversationsPage>(); break;
                case "model-picker": OpenDetails<ModelPickerPage>(null, "global"); break;
                case "memory": OpenDetails<MemoryPage>(null, "global"); break;
            }
        }

        private void SearchToggle_Click(object sender, RoutedEventArgs e) { OpenDetails<GlobalSearchPage>(); }

        private void RefreshAttachmentHint()
        {
            PendingAttachmentBar.Visibility = _pendingAttachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var chips = new List<Button>();
            foreach (var attachment in _pendingAttachments) {
                var item = attachment;
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(new TextBlock { Text = "\uE8A5", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13,
                    Foreground = FindBrush("MidBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
                row.Children.Add(new TextBlock { Text = item.Name ?? "", MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(new TextBlock { Text = "\uE711", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 10,
                    Foreground = FindBrush("MidBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
                var button = new Button { Content = row, Style = FindStyle("AttachChipButton") };
                AutomationProperties.SetName(button, "移除附件 " + item.Name);
                button.Click += delegate { _pendingAttachments.Remove(item); RefreshAttachmentHint(); };
                chips.Add(button);
            }
            PendingAttachmentList.ItemsSource = chips;
        }

        private void ChatMenu_Click(object sender, RoutedEventArgs e)
        {
            // 常用的在上（快捷消息、朗读、翻译），设置类在分隔线下面
            var menu = new MenuFlyout();
            menu.Items.Add(BuildQuickMessagesMenu());

            // 权限与模型选择已搬到输入框左侧的「+」面板，这里不再重复。

            if (!_services.Chat.IsDraft)
            {
                AddMenu(menu, "朗读最后回复", async delegate { await SpeakLastAsync(); });
                AddMenu(menu, "翻译最后回复", async delegate { await TranslateLastAsync(); });
                menu.Items.Add(new MenuFlyoutSeparator());

                AddMenu(menu, "会话设置", delegate { OpenDetails<ChatSettingsPage>(); });
                AddMenu(menu, "群聊成员", delegate { OpenDetails<GroupPage>(); });
                AddMenu(menu, "压缩上下文", delegate { OpenDetails<ContextPage>(); });
                AddMenu(menu, "文件与附件", delegate { OpenDetails<FilesPage>(null, "attachments"); });
                AddMenu(menu, "用量", delegate { OpenDetails<DiagnosticsPage>(null, "usage"); });
            }
            else
            {
                menu.Items.Add(new MenuFlyoutItem { Text = "发出第一条消息后可修改会话设置", IsEnabled = false });
            }
            menu.ShowAt((FrameworkElement)sender);
        }


        private static void AddMenu(MenuFlyout menu, string text, Action action)
        {
            var item = new MenuFlyoutItem { Text = text }; item.Click += delegate { action(); }; menu.Items.Add(item);
        }

        private void TimelineList_Holding(object sender, HoldingRoutedEventArgs e)
        {
            if (e.HoldingState != Windows.UI.Input.HoldingState.Started) return;
            DependencyObject element = e.OriginalSource as DependencyObject; RowVm row = null;
            while (element != null) {
                var framework = element as FrameworkElement;
                row = framework != null ? framework.DataContext as RowVm : null;
                if (row != null) break;
                element = VisualTreeHelper.GetParent(element);
            }
            if (row == null || row.Row.Source == null) return;
            var message = _services.Chat.Conversation.Messages.FirstOrDefault(x => x.Id == row.Row.Source.MessageId);
            if (message == null) return;
            var menu = new MenuFlyout();
            AddMenu(menu, "复制", delegate {
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage(); data.SetText(message.Content);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            });
            AddMenu(menu, "编辑为新候选", delegate { OpenDetails<MessageEditPage>(null, null, message); });
            AddMenu(menu, "从这里创建分支", delegate { OpenDetails<MessageEditPage>(null, "fork", message); });
            AddMenu(menu, "删除", async delegate {
                if (_sending) { await ShowSimpleMessageAsync("正在生成，请先停止。"); return; }
                var result = await new ContentDialog { Title = "删除消息？", Content = "原候选仍会保留，当前消息将从活跃历史中移除。",
                    PrimaryButtonText = "删除", SecondaryButtonText = "取消" }.ShowAsync();
                if (result != ContentDialogResult.Primary) return;
                _services.Chat.Conversation.Messages.Remove(message);
                _services.Chat.Conversation.Summary = ""; _services.Chat.Conversation.SummarizedUpTo = -1;
                await _services.Workspace.SaveConversationAsync(_services.Chat.ProfileSlug, _services.Chat.Conversation);
                await RenderAsync();
            });
            menu.ShowAt(TimelineList, e.GetPosition(TimelineList)); e.Handled = true;
        }

        private ScrollViewer _timelineScroll;
        private bool _followTail = true;
        private bool _suppressScrollObservation;
        private int _renderGeneration;
        private static T FindChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) {
                var child = VisualTreeHelper.GetChild(parent, i);
                var match = child as T; if (match != null) return match;
                match = FindChild<T>(child); if (match != null) return match;
            }
            return null;
        }
        private void BindTimelineScroll()
        {
            if (_timelineScroll != null) return;
            TimelineList.ApplyTemplate();
            _timelineScroll = FindChild<ScrollViewer>(TimelineList);
            if (_timelineScroll == null) return;
            _timelineScroll.ViewChanged += delegate {
                if (_suppressScrollObservation) return;
                _followTail = _timelineScroll.ScrollableHeight - _timelineScroll.VerticalOffset < 80;
                ReturnToBottomButton.Visibility = _followTail ? Visibility.Collapsed : Visibility.Visible;
            };
        }
        private void ReturnToBottom_Click(object sender, RoutedEventArgs e)
        {
            _followTail = true; ReturnToBottomButton.Visibility = Visibility.Collapsed; ScrollToEnd();
        }
        private int _historyLimit;
        private string _historyConversationId = "";
        private bool _loadingHistory;
        private async void LoadHistory_Click(object sender, RoutedEventArgs e)
        {
            var anchor = _rows.FirstOrDefault(x => x.Row.Source != null);
            _historyLimit += _services.Workspace.Settings.HistoryPageSize;
            _followTail = false;
            _loadingHistory = true;
            try {
                await RenderAsync();
                if (anchor != null) {
                    var row = _rows.FirstOrDefault(x => x.Row.Key == anchor.Row.Key);
                    if (row != null) TimelineList.ScrollIntoView(row);
                }
            } catch (Exception ex) { App.WriteCrashLog("HISTORY", ex); }
            finally { _loadingHistory = false; }
        }

        private void ProcessSummary_Click(object sender, RoutedEventArgs e)
        {
            var framework = sender as FrameworkElement;
            var row = framework != null ? framework.DataContext as RowVm : null;
            if (row != null) row.ToggleRail();
        }

        private StepRecord _liveReasoning;
        private readonly System.Text.StringBuilder _reasoningText = new System.Text.StringBuilder();
        private bool _reasoningDirty;

        private void AppendReasoningDelta(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            _reasoningText.Append(text);
            if (_liveReasoning == null)
            {
                _liveReasoning = new StepRecord
                {
                    Kind = StepKind.Reasoning,
                    State = StepState.Running,
                    Title = "思考",
                    Body = text,
                    StartedAtUtc = DateTimeOffset.UtcNow
                };
                _liveSteps.Add(_liveReasoning);
                var ignored = RenderAsync();
            }
            else _reasoningDirty = true;
            EnsureStreamTimer();
        }

        private void ClearLiveReasoning()
        {
            if (_liveReasoning != null) _liveSteps.Remove(_liveReasoning);
            _liveReasoning = null;
            _reasoningText.Clear();
            _reasoningDirty = false;
        }

        private void FlushStreaming()
        {
            if (_reasoningDirty && _liveReasoning != null)
            {
                _reasoningDirty = false;
                _liveReasoning.Body = _reasoningText.ToString();
                foreach (var row in _rows)
                    if (row.Kind == RowKind.Process && row.Row.Steps.Contains(_liveReasoning))
                        row.RaiseProcessChanged();
                ScrollToEnd();
            }

            int target = _streamingText.Length;
            if (!_streamDirty || _shownLength >= target) {
                // 追平了就停表，下一段增量到来时 AppendDelta 会重新启动
                _streamDirty = false;
                if (_streamTimer != null) _streamTimer.Stop();
                return;
            }
            if (_streamingRow == null) {
                _streamingRow = new RowVm(new TimelineRow { Kind = RowKind.Output, Key = "stream", Text = "" });
                _rows.Add(_streamingRow);
            }
            _shownLength = NextTypewriterLength(_shownLength, target);
            _streamingRow.Row.Text = _streamingText.ToString(0, _shownLength);
            _streamingRow.RaiseChanged(); ScrollToEnd();
        }

        // 打字机：每个节拍只露出积压的一部分，约 TypewriterCatchUpTicks 拍追平。
        // 积压多时步子自动变大，所以不会落后模型；每拍都要整段重排 Markdown，
        // 节拍不能太密，手机上放宽到 100ms。
        private static readonly int TypewriterTickMs = ThemeHelper.IsMobile ? 100 : 50;
        private const int TypewriterCatchUpTicks = 6;
        private static readonly int TypewriterMinStep = ThemeHelper.IsMobile ? 3 : 2;
        private int _shownLength;

        private int NextTypewriterLength(int shown, int target)
        {
            int remaining = target - shown;
            int step = Math.Max(TypewriterMinStep, (remaining + TypewriterCatchUpTicks - 1) / TypewriterCatchUpTicks);
            int next = Math.Min(target, shown + step);
            // 不把代理对（emoji 等）劈成两半
            if (next < target && char.IsHighSurrogate(_streamingText[next - 1])) next++;
            return next;
        }
    }
}
