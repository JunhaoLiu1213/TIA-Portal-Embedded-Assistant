using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace TiaAssistant.AddIn
{
    public partial class SettingsWindow : Window
    {
        private const double ChatBaseWidth = 396;
        private const double ChatBaseHeight = 248;

        private readonly List<AgentConfig> _agents;
        private readonly UiSettings _ui;
        private readonly double _originalScale;
        private double _originalChatWidth;
        private double _originalChatHeight;
        private string _activeId;
        private AgentConfig _selected;
        private bool _loading = true;

        internal PetWindow PetHost { get; set; }
        internal bool Saved { get; private set; }
        private void CancelSettings(object sender, RoutedEventArgs e) => Close();

        public SettingsWindow()
        {
            InitializeComponent();

            var document = AgentsStore.Current;
            _agents = document.Agents.Select(a => a.Clone()).ToList();
            _ui = document.Ui == null ? new UiSettings() : document.Ui.Clone();
            _originalScale = _ui.PetScale <= 0 ? 1.0 : _ui.PetScale;
            if (_ui.ChatWidth == 260 && _ui.ChatHeight == 300)
            {
                _ui.ChatWidth = ChatBaseWidth;
                _ui.ChatHeight = ChatBaseHeight;
            }
            _originalChatWidth = _ui.ChatWidth;
            _originalChatHeight = _ui.ChatHeight;
            _activeId = document.ActiveId;

            _loading = true;
            TurnsBox.Text = (document.MaxHistoryTurns > 0 ? document.MaxHistoryTurns : 12).ToString();
            LoadUi();
            _loading = false;

            RefreshList(_agents.FirstOrDefault(a => a.Id == _activeId) ?? _agents.FirstOrDefault());
        }

        private void LoadUi()
        {
            var scale = _ui.PetScale <= 0 ? 1.0 : _ui.PetScale;
            ScaleSlider.Value = scale;
            ScaleBox.Text = scale.ToString("0.00");

            BubbleToggle.IsChecked = _ui.BubbleEnabled;
            SnapToggle.IsChecked = _ui.SnapEnabled;
            HideMenuToggle.IsChecked = _ui.HideMenuButton;
            GapToggle.IsChecked = _ui.ScrollGapPx > 0;
            GapBox.Text = (_ui.ScrollGapPx > 0 ? _ui.ScrollGapPx : 17).ToString();
            GapBox.IsEnabled = _ui.ScrollGapPx > 0;

            MemoryEnabledBox.IsChecked = MemoryPolicy.Enabled;
            PrivacyModeBox.IsChecked = MemoryPolicy.PrivacyMode;

            var chatScale = ChatScaleFromSize(_ui.ChatWidth);
            ChatScaleSlider.Value = chatScale;
            ChatScaleBox.Text = chatScale.ToString("0.00");

            PopulateCharacters();
            PopulateSkins();
            PopulateSounds();
            UpdateCharacterLabelBox();
            UpdateSkinLabelBox();
        }

        private void PopulateSounds()
        {
            var current = string.IsNullOrWhiteSpace(_ui.ClickSound) ? "default" : _ui.ClickSound;

            SoundBox.Items.Clear();
            SoundBox.Items.Add(new ComboBoxItem { Content = "默认音效", Tag = "default" });

            if (_ui.CustomSounds != null)
            {
                foreach (var name in _ui.CustomSounds)
                {
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    SoundBox.Items.Add(new ComboBoxItem { Content = name, Tag = name });
                }
            }

            foreach (var item in SoundBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Tag as string, current, StringComparison.OrdinalIgnoreCase))
                {
                    SoundBox.SelectedItem = item;
                    return;
                }
            }

            SoundBox.SelectedIndex = 0;
        }

        private void PopulateCharacters()
        {
            var current = string.IsNullOrWhiteSpace(_ui.Character) ? "whale" : _ui.Character;

            CharacterBox.Items.Clear();
            var usesDynamicSkin = !string.IsNullOrWhiteSpace(_ui.DynamicSkin);
            if (usesDynamicSkin)
            {
                // 动态皮肤生效时角色图片不参与显示。这里不要预先选中旧角色，否则用户点同一个角色
                // （例如默认小博下之前存的是 DS 娘）不会触发 SelectionChanged，看起来就是“切不了角色”。
                CharacterBox.Items.Add(new ComboBoxItem { Content = "当前显示动态皮肤（选择角色会切回静态立绘）", Tag = string.Empty });
            }
            CharacterBox.Items.Add(new ComboBoxItem { Content = "小鲸鱼", Tag = "whale" });
            CharacterBox.Items.Add(new ComboBoxItem { Content = "DS 娘", Tag = "dsniang" });

            if (_ui.CustomCharacters != null)
            {
                for (var i = 0; i < _ui.CustomCharacters.Count; i++)
                {
                    var name = _ui.CustomCharacters[i];
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    var label = _ui.CustomCharacterLabels != null && i < _ui.CustomCharacterLabels.Count
                                && !string.IsNullOrWhiteSpace(_ui.CustomCharacterLabels[i])
                        ? _ui.CustomCharacterLabels[i].Trim()
                        : FriendlyCharacterLabel(name, i);
                    CharacterBox.Items.Add(new ComboBoxItem { Content = label, Tag = name });
                }
            }

            foreach (var item in CharacterBox.Items.OfType<ComboBoxItem>())
            {
                if (usesDynamicSkin && string.IsNullOrEmpty(item.Tag as string))
                {
                    CharacterBox.SelectedItem = item;
                    return;
                }
                if (string.Equals(item.Tag as string, current, StringComparison.OrdinalIgnoreCase))
                {
                    CharacterBox.SelectedItem = item;
                    return;
                }
            }

            CharacterBox.SelectedIndex = 0;
        }

        private void SelectCharacterPlaceholder()
        {
            var placeholder = CharacterBox.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(it => string.IsNullOrEmpty(it.Tag as string));
            if (placeholder == null) return;
            var wasLoading = _loading;
            _loading = true;
            try { CharacterBox.SelectedItem = placeholder; }
            finally { _loading = wasLoading; }
        }

        private static bool LooksLikeOpaqueImageId(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length < 16) return false;
            var trimmed = name.Trim();
            var allowed = 0;
            foreach (var ch in trimmed)
            {
                if (char.IsDigit(ch) || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F') || ch == '-' || ch == '_') allowed++;
            }
            return allowed >= trimmed.Length - 1 && allowed <= trimmed.Length;
        }

        private static string FriendlyCharacterLabel(string name, int index)
        {
            // 有些导入源（临时文件/剪贴板/复制图片）文件名叫 GUID/哈希；直接显示会像乱码，默认给人能看的名字。
            return LooksLikeOpaqueImageId(name) ? "自定义角色 " + (index + 1) : (name ?? string.Empty);
        }

        private void UpdateCharacterLabelBox()
        {
            var wasLoading = _loading;
            _loading = true;
            try
            {
                var tag = (CharacterBox.SelectedItem as ComboBoxItem)?.Tag as string;
                var index = _ui.CustomCharacters == null || string.IsNullOrWhiteSpace(tag)
                    ? -1 : _ui.CustomCharacters.FindIndex(n => string.Equals(n, tag, StringComparison.OrdinalIgnoreCase));
                CharacterLabelBox.IsEnabled = index >= 0;
                CharacterLabelBox.Text = index >= 0
                    ? (_ui.CustomCharacterLabels != null && index < _ui.CustomCharacterLabels.Count && !string.IsNullOrWhiteSpace(_ui.CustomCharacterLabels[index])
                        ? _ui.CustomCharacterLabels[index].Trim() : FriendlyCharacterLabel(tag, index))
                    : string.Empty;
                CharacterLabelBox.ToolTip = index >= 0
                    ? "只改导入图片的显示名，不改图片文件；可改成中文"
                    : "内置角色使用固定名称；导入图片后可改名";
            }
            finally { _loading = wasLoading; }
        }

        private void OnCharacterLabelChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading || _ui == null) return;
            if (!(CharacterBox.SelectedItem is ComboBoxItem item)) return;
            var tag = item.Tag as string;
            var index = _ui.CustomCharacters == null || string.IsNullOrWhiteSpace(tag)
                ? -1 : _ui.CustomCharacters.FindIndex(n => string.Equals(n, tag, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return;

            var label = (CharacterLabelBox.Text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (label.Length > 32) label = label.Substring(0, 32).Trim();
            if (label.Length == 0) label = FriendlyCharacterLabel(tag, index);
            if (_ui.CustomCharacterLabels == null) _ui.CustomCharacterLabels = new List<string>();
            while (_ui.CustomCharacterLabels.Count < _ui.CustomCharacters.Count) _ui.CustomCharacterLabels.Add(string.Empty);
            _ui.CustomCharacterLabels[index] = label;
            item.Content = label;
        }

        private void PopulateSkins()
        {
            var current = _ui.DynamicSkin ?? string.Empty;

            SkinBox.Items.Clear();
            SkinBox.Items.Add(new ComboBoxItem { Content = "静态立绘", Tag = string.Empty });
            SkinBox.Items.Add(new ComboBoxItem { Content = "小博（像素机器猫·默认）", Tag = "xiaobo" });
            SkinBox.Items.Add(new ComboBoxItem { Content = "MiMo 娘（像素·10动作）", Tag = "mimo" });
            SkinBox.Items.Add(new ComboBoxItem { Content = "蓝发桌宠（内置）", Tag = "bluepet" });

            if (_ui.CustomSkins != null)
            {
                for (var i = 0; i < _ui.CustomSkins.Count; i++)
                {
                    var name = _ui.CustomSkins[i];
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    var label = _ui.CustomSkinLabels != null && i < _ui.CustomSkinLabels.Count
                                && !string.IsNullOrWhiteSpace(_ui.CustomSkinLabels[i])
                        ? _ui.CustomSkinLabels[i].Trim()
                        : name;
                    SkinBox.Items.Add(new ComboBoxItem { Content = label, Tag = name });
                }
            }

            foreach (var item in SkinBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(
                    item.Tag as string ?? string.Empty,
                    current,
                    StringComparison.OrdinalIgnoreCase))
                {
                    SkinBox.SelectedItem = item;
                    return;
                }
            }

            SkinBox.SelectedIndex = 0;
        }

        private void UpdateSkinLabelBox()
        {
            var wasLoading = _loading;
            _loading = true;
            try
            {
                var tag = (SkinBox.SelectedItem as ComboBoxItem)?.Tag as string;
                var index = _ui.CustomSkins == null || string.IsNullOrWhiteSpace(tag)
                    ? -1 : _ui.CustomSkins.FindIndex(n => string.Equals(n, tag, StringComparison.OrdinalIgnoreCase));
                SkinLabelBox.IsEnabled = index >= 0;
                SkinLabelBox.Text = index >= 0
                    ? (_ui.CustomSkinLabels != null && index < _ui.CustomSkinLabels.Count && !string.IsNullOrWhiteSpace(_ui.CustomSkinLabels[index])
                        ? _ui.CustomSkinLabels[index].Trim() : tag)
                    : string.Empty;
                SkinLabelBox.ToolTip = index >= 0
                    ? "只修改导入的自定义皮肤显示名，不移动文件；可改成中文"
                    : "内置皮肤使用固定名称；导入自定义皮肤后可改名";
            }
            finally { _loading = wasLoading; }
        }

        private void OnSkinLabelChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading || _ui == null) return;
            if (!(SkinBox.SelectedItem is ComboBoxItem item)) return;
            var tag = item.Tag as string;
            var index = _ui.CustomSkins == null || string.IsNullOrWhiteSpace(tag)
                ? -1 : _ui.CustomSkins.FindIndex(n => string.Equals(n, tag, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return;

            var label = (SkinLabelBox.Text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (label.Length > 32) label = label.Substring(0, 32).Trim();
            if (label.Length == 0) label = tag;
            if (_ui.CustomSkinLabels == null) _ui.CustomSkinLabels = new List<string>();
            while (_ui.CustomSkinLabels.Count < _ui.CustomSkins.Count) _ui.CustomSkinLabels.Add(string.Empty);
            _ui.CustomSkinLabels[index] = label;
            item.Content = label;
        }

        private void OnImportSkin(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择动态皮肤包（zip）",
                Filter = "动态皮肤包|*.zip|所有文件|*.*"
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(AppPaths.SkinsDir);

                var baseName = Path.GetFileNameWithoutExtension(dialog.FileName);
                if (string.IsNullOrWhiteSpace(baseName))
                {
                    baseName = "skin";
                }

                var name = baseName;
                var index = 1;
                while (Directory.Exists(Path.Combine(AppPaths.SkinsDir, name)))
                {
                    name = baseName + "_" + index;
                    index++;
                }

                var target = Path.Combine(AppPaths.SkinsDir, name);
                Directory.CreateDirectory(target);

                using (var zip = ZipFile.OpenRead(dialog.FileName))
                {
                    foreach (var entry in zip.Entries)
                    {
                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            continue;
                        }

                        var isConfig = string.Equals(entry.Name, "animation.json", StringComparison.OrdinalIgnoreCase);
                        var isAtlas = string.Equals(entry.Name, "pet-sprites.png", StringComparison.OrdinalIgnoreCase);
                        if (!isConfig && !isAtlas)
                        {
                            continue;
                        }

                        entry.ExtractToFile(Path.Combine(target, entry.Name), true);
                    }
                }

                if (!File.Exists(Path.Combine(target, "animation.json"))
                    || !File.Exists(Path.Combine(target, "pet-sprites.png")))
                {
                    Directory.Delete(target, true);
                    HintText.Text = "皮肤包缺少 animation.json 或 pet-sprites.png";
                    return;
                }

                if (_ui.CustomSkins == null)
                {
                    _ui.CustomSkins = new List<string>();
                }

                _ui.CustomSkins.Add(name);
                if (_ui.CustomSkinLabels == null) _ui.CustomSkinLabels = new List<string>();
                while (_ui.CustomSkinLabels.Count < _ui.CustomSkins.Count - 1) _ui.CustomSkinLabels.Add(string.Empty);
                _ui.CustomSkinLabels.Add(name);
                _ui.DynamicSkin = name;

                BluePetAnimator.Invalidate();
                PopulateSkins();
                PetHost?.ReloadCharacter();
                HintText.Text = "已导入动态皮肤：" + name + "，保存后生效";
            }
            catch (Exception ex)
            {
                AppLog.Error("导入动态皮肤失败", ex);
                HintText.Text = "导入失败：" + ex.Message;
            }
        }

        private void RefreshList(AgentConfig select)
        {
            AgentList.ItemsSource = null;
            AgentList.ItemsSource = _agents;
            AgentList.SelectedItem = select ?? _agents.FirstOrDefault();
        }

        private void OnSelectAgent(object sender, SelectionChangedEventArgs e)
        {
            if (_loading)
            {
                return;
            }

            _selected = AgentList.SelectedItem as AgentConfig;
            LoadFields(_selected);
        }

        private void LoadFields(AgentConfig agent)
        {
            _loading = true;
            try
            {
                NameBox.Text = agent == null ? string.Empty : agent.Name;
                BaseUrlBox.Text = agent == null ? string.Empty : agent.BaseUrl;
                ModelBox.Text = agent == null ? string.Empty : agent.Model;
                ToolBaseUrlBox.Text = agent == null ? string.Empty : (agent.ToolBaseUrl ?? string.Empty);
                ToolModelBox.Text = agent == null ? string.Empty : (agent.ToolModel ?? string.Empty);
                VisionModelBox.Text = agent == null ? string.Empty : (agent.VisionModel ?? string.Empty);
                ToolKeyBox.Password = agent == null || agent.ToolApiKey == null ? string.Empty : agent.ToolApiKey;
                ProjectConsentBox.IsChecked = agent?.AllowsProject == true;
                WriteConsentBox.IsChecked = agent?.AllowsWrites == true;
                RefreshEndpointHint();
                PromptBox.Text = agent == null ? string.Empty : agent.SystemPrompt;
                KeyBox.Password = agent == null || agent.ApiKey == null ? string.Empty : agent.ApiKey;
                SelectKind(agent == null || string.IsNullOrWhiteSpace(agent.Kind) ? "openai" : agent.Kind);
                HintText.Text = agent != null && agent.Id == _activeId ? "当前使用中的 Agent" : string.Empty;
            }
            finally
            {
                _loading = false;
            }
        }

        private void SelectKind(string kind)
        {
            foreach (var item in KindBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Content as string, kind, StringComparison.OrdinalIgnoreCase))
                {
                    KindBox.SelectedItem = item;
                    return;
                }
            }

            KindBox.SelectedIndex = 0;
        }

        private void OnFieldChanged(object sender, RoutedEventArgs e)
        {
            if (_loading || _selected == null)
            {
                return;
            }

            _selected.Name = NameBox.Text;
            _selected.BaseUrl = BaseUrlBox.Text;
            _selected.Model = ModelBox.Text;
            _selected.ToolBaseUrl = ToolBaseUrlBox.Text;
            _selected.ToolModel = ToolModelBox.Text;
            _selected.VisionModel = VisionModelBox.Text;
            _selected.SystemPrompt = PromptBox.Text;
            _selected.Kind = (KindBox.SelectedItem as ComboBoxItem) == null
                ? "openai"
                : (string)((ComboBoxItem)KindBox.SelectedItem).Content;
            RefreshEndpointHint();

            if (!_selected.AllowsProject)
            {
                _selected.SetProjectConsent(false);
                ProjectConsentBox.IsChecked = false;
            }
            RefreshConsentState();
            if (ReferenceEquals(sender, NameBox))
            {
                AgentList.Items.Refresh();
            }
        }

        private void RefreshEndpointHint()
        {
            try
            {
                if (_selected != null && _selected.IsCloud)
                    ModelEndpoint.ResolveResponses(BaseUrlBox.Text);
                else
                    ModelEndpoint.Resolve(BaseUrlBox.Text);
                if (_selected != null && _selected.IsCloud)
                {
                    if (!string.IsNullOrWhiteSpace(ToolBaseUrlBox.Text))
                        ModelEndpoint.Resolve(ToolBaseUrlBox.Text);
                    EndpointHint.Text = "云端 Agent 使用 Responses API：托管 Agent 负责知识问答；读取/修改工程改由下方“工具地址/工具模型/工具密钥”的 OpenAI 兼容云端端点执行工具循环（工具仍在本机）。"
                        + " Base URL 可填根地址、/v1 或完整 /v1/responses（仅转发 api-version 查询参数）；单次最多 180 秒。";
                    EndpointHint.Visibility = Visibility.Visible;
                    ToolEndpointPanel.Visibility = Visibility.Visible;
                    ProjectConsentBox.IsEnabled = _selected.HasToolEndpoint;
                }
                else
                {
                    EndpointHint.Text = "";
                    EndpointHint.Visibility = Visibility.Collapsed;
                    ToolEndpointPanel.Visibility = Visibility.Collapsed;
                    ProjectConsentBox.IsEnabled = true;
                }
            }
            catch (ArgumentException ex)
            {
                EndpointHint.Text = ex.Message + " 当前地址不能调用模型，其他设置仍可保存。";
                EndpointHint.Visibility = Visibility.Visible;
                ProjectConsentBox.IsEnabled = false;
                if (_selected != null && _selected.IsCloud) ToolEndpointPanel.Visibility = Visibility.Visible;
            }
            RefreshConsentState();
        }

        private void RefreshConsentState()
        {
            if (_selected == null)
            {
                return;
            }

            ProjectConsentBox.IsChecked = _selected.AllowsProject;
            WriteConsentBox.IsChecked = _selected.AllowsWrites;
            WriteConsentBox.IsEnabled = ProjectConsentBox.IsEnabled && _selected.AllowsProject;
        }

        private void OnProjectConsent(object sender, RoutedEventArgs e)
        {
            if (_loading || _selected == null) return;
            _selected.SetProjectConsent(ProjectConsentBox.IsChecked == true);
            RefreshConsentState();
            HintText.Text = _selected.AllowsProject
                ? "保存后允许当前模型读取分析工程"
                : "工程数据仅在本地处理";
        }

        private void OnWriteConsent(object sender, RoutedEventArgs e)
        {
            if (_loading || _selected == null) return;
            _selected.SetWriteConsent(WriteConsentBox.IsChecked == true);
            RefreshConsentState();
            HintText.Text = _selected.AllowsWrites
                ? "保存后允许此模型修改工程（仍需逐次确认）"
                : "模型只能读取、分析和编译";
        }

        private void OnMemoryPolicyChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;
            MemoryPolicy.SetEnabled(MemoryEnabledBox.IsChecked == true);
            MemoryPolicy.SetPrivacy(PrivacyModeBox.IsChecked == true);
            HintText.Text = "记忆设置已更新（即时生效）。" + MemoryPolicy.StatusText();
        }

        private void OnKeyChanged(object sender, RoutedEventArgs e)
        {
            if (_loading || _selected == null)
            {
                return;
            }

            _selected.ApiKey = KeyBox.Password;
            _selected.SetProjectConsent(false);
            RefreshConsentState();
        }

        private void OnToolKeyChanged(object sender, RoutedEventArgs e)
        {
            if (_loading || _selected == null)
            {
                return;
            }

            _selected.ToolApiKey = ToolKeyBox.Password;
            if (!_selected.AllowsProject)
            {
                _selected.SetProjectConsent(false);
                ProjectConsentBox.IsChecked = false;
            }
            RefreshEndpointHint();
        }

        private void OnUiChanged(object sender, RoutedEventArgs e)
        {
            if (_loading || _ui == null)
            {
                return;
            }

            _ui.BubbleEnabled = BubbleToggle.IsChecked == true;
            _ui.SnapEnabled = SnapToggle.IsChecked == true;
            _ui.HideMenuButton = HideMenuToggle.IsChecked == true;

            int gap;
            if (int.TryParse(GapBox.Text, out gap) && gap >= 0)
            {
                _ui.ScrollGapPx = gap;
            }
        }

        private void OnSkinChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading || _ui == null) return;
            if (!(SkinBox.SelectedItem is ComboBoxItem skin)) return;
            _ui.DynamicSkin = skin.Tag as string ?? string.Empty;
            UpdateSkinLabelBox();
            if (!string.IsNullOrWhiteSpace(_ui.DynamicSkin)) SelectCharacterPlaceholder();
        }

        private void OnCharacterChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading || _ui == null) return;
            if (!(CharacterBox.SelectedItem is ComboBoxItem item)) return;

            var character = item.Tag as string ?? string.Empty;
            if (character.Length > 0)
            {
                _ui.Character = character;
                if (!string.IsNullOrWhiteSpace(_ui.DynamicSkin))
                {
                    // 用户主动点角色 = 要显示这张静态图片；自动把动态皮肤切回“静态立绘”，
                    // 否则小博会继续盖住选中的角色（这就是之前“切不了角色”的根因）。
                    _ui.DynamicSkin = string.Empty;
                    var staticSkin = SkinBox.Items.OfType<ComboBoxItem>()
                        .FirstOrDefault(it => string.IsNullOrEmpty(it.Tag as string));
                    if (staticSkin != null)
                    {
                        _loading = true;
                        try { SkinBox.SelectedItem = staticSkin; }
                        finally { _loading = false; }
                    }
                    UpdateSkinLabelBox();
                }
            }
            UpdateCharacterLabelBox();
        }


        private void OnScaleSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading || _ui == null)
            {
                return;
            }

            _ui.PetScale = Math.Round(e.NewValue, 2);
            _loading = true;
            ScaleBox.Text = _ui.PetScale.ToString("0.00");
            _loading = false;
            PetHost?.PreviewPetScale(_ui.PetScale);
        }

        private void OnScaleBoxChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading || _ui == null)
            {
                return;
            }

            double value;
            if (double.TryParse(ScaleBox.Text, out value) && value >= 0.6 && value <= 2.0)
            {
                _ui.PetScale = Math.Round(value, 2);
                _loading = true;
                ScaleSlider.Value = _ui.PetScale;
                _loading = false;
                PetHost?.PreviewPetScale(_ui.PetScale);
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            if (!Saved)
            {
                PetHost?.PreviewPetScale(_originalScale);
                PetHost?.PreviewChatSize(_originalChatWidth, _originalChatHeight);
            }

            base.OnClosed(e);
        }

        private void OnGapToggleChanged(object sender, RoutedEventArgs e)
        {
            if (_loading || _ui == null)
            {
                return;
            }

            var enabled = GapToggle.IsChecked == true;
            GapBox.IsEnabled = enabled;

            int gap;
            _ui.ScrollGapPx = enabled && int.TryParse(GapBox.Text, out gap) && gap >= 0 ? gap : 0;
        }

        private void OnImportCharacter(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择角色图片",
                Filter = "图片|*.png;*.jpg;*.jpeg|所有文件|*.*"
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(AppPaths.CharactersDir);

                var baseName = Path.GetFileNameWithoutExtension(dialog.FileName);
                if (string.IsNullOrWhiteSpace(baseName))
                {
                    baseName = "角色";
                }

                var fileName = baseName;
                var index = 1;
                while (File.Exists(Path.Combine(AppPaths.CharactersDir, fileName + ".png")))
                {
                    fileName = baseName + "_" + index;
                    index++;
                }

                File.Copy(dialog.FileName, Path.Combine(AppPaths.CharactersDir, fileName + ".png"), true);

                if (_ui.CustomCharacters == null)
                {
                    _ui.CustomCharacters = new List<string>();
                }

                _ui.CustomCharacters.Add(fileName);
                if (_ui.CustomCharacterLabels == null) _ui.CustomCharacterLabels = new List<string>();
                while (_ui.CustomCharacterLabels.Count < _ui.CustomCharacters.Count - 1) _ui.CustomCharacterLabels.Add(string.Empty);
                _ui.CustomCharacterLabels.Add(FriendlyCharacterLabel(baseName, _ui.CustomCharacters.Count - 1));
                _ui.Character = fileName;
                _ui.DynamicSkin = string.Empty;

                PopulateSkins();
                PopulateCharacters();
                UpdateCharacterLabelBox();
                PetHost?.ReloadCharacter();
                HintText.Text = "已导入角色，可在“角色显示名”改成中文名，保存后生效";
            }
            catch (Exception ex)
            {
                AppLog.Error("导入角色图失败", ex);
                HintText.Text = "导入失败：" + ex.Message;
            }
        }

        private void OnOpenResources(object sender, RoutedEventArgs e)
        {
            try
            {
                AppPaths.Ensure();
                Process.Start("explorer.exe", AppPaths.Dir);
            }
            catch (Exception ex)
            {
                HintText.Text = "打开目录失败：" + ex.Message;
            }
        }

        private void OnImportSound(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择点击音效（WAV）",
                Filter = "WAV 音频|*.wav|所有文件|*.*"
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(AppPaths.SoundsDir);

                var baseName = Path.GetFileNameWithoutExtension(dialog.FileName);
                if (string.IsNullOrWhiteSpace(baseName))
                {
                    baseName = "音效";
                }

                var fileName = baseName;
                var index = 1;
                while (File.Exists(Path.Combine(AppPaths.SoundsDir, fileName + ".wav")))
                {
                    fileName = baseName + "_" + index;
                    index++;
                }

                File.Copy(dialog.FileName, Path.Combine(AppPaths.SoundsDir, fileName + ".wav"), true);

                if (_ui.CustomSounds == null)
                {
                    _ui.CustomSounds = new List<string>();
                }

                _ui.CustomSounds.Add(fileName);
                _ui.ClickSound = fileName;

                PopulateSounds();
                HintText.Text = "已新增音效：" + fileName + "，保存后生效";
            }
            catch (Exception ex)
            {
                AppLog.Error("导入音效失败", ex);
                HintText.Text = "导入失败：" + ex.Message;
            }
        }

        private void OnChatScaleSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_loading || _ui == null || ChatScaleBox == null)
            {
                return;
            }

            var scale = ClampChatScale(e.NewValue);
            _loading = true;
            ChatScaleBox.Text = scale.ToString("0.00");
            _loading = false;
            ApplyChatScale(scale);
        }

        private void OnChatScaleBoxChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading || _ui == null || ChatScaleSlider == null)
            {
                return;
            }

            double scale;
            if (double.TryParse(ChatScaleBox.Text, out scale) && scale >= 0.6 && scale <= 2.0)
            {
                scale = ClampChatScale(scale);
                _loading = true;
                ChatScaleSlider.Value = scale;
                _loading = false;
                ApplyChatScale(scale);
            }
        }

        private static double ClampChatScale(double scale)
        {
            return scale < 0.6 ? 0.6 : (scale > 2.0 ? 2.0 : scale);
        }

        private static double ChatScaleFromSize(double width)
        {
            return width <= 0 ? 1.0 : ClampChatScale(width / ChatBaseWidth);
        }

        private void ApplyChatScale(double scale)
        {
            _ui.ChatWidth = Math.Max(292, Math.Min(820, ChatBaseWidth * scale));
            _ui.ChatHeight = Math.Max(228, Math.Min(640, ChatBaseHeight * scale));
            PetHost?.PreviewChatScale(scale);
        }

        private void OnAdd(object sender, RoutedEventArgs e)
        {
            var agent = new AgentConfig
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "新 Agent",
                Kind = "openai",
                BaseUrl = "https://api.openai.com/v1",
                ApiKey = string.Empty,
                Model = "gpt-4o-mini",
                SystemPrompt = AgentsStore.DefaultSystemPrompt
            };

            _agents.Add(agent);
            RefreshList(agent);
        }

        private void OnDelete(object sender, RoutedEventArgs e)
        {
            var agent = AgentList.SelectedItem as AgentConfig;
            if (agent == null)
            {
                return;
            }

            if (_agents.Count <= 1)
            {
                HintText.Text = "至少保留一个 Agent";
                return;
            }

            _agents.Remove(agent);
            if (_activeId == agent.Id)
            {
                _activeId = _agents[0].Id;
            }

            RefreshList(_agents[0]);
        }

        private void OnSetActive(object sender, RoutedEventArgs e)
        {
            var agent = AgentList.SelectedItem as AgentConfig;
            if (agent == null)
            {
                return;
            }

            _activeId = agent.Id;
            HintText.Text = "切换为：" + agent.Name + "（保存后生效）";
        }

        private void OnSave(object sender, RoutedEventArgs e)
        {
            var invalid = _agents.FirstOrDefault(a =>
                string.IsNullOrWhiteSpace(a.Name)
                || string.IsNullOrWhiteSpace(a.BaseUrl)
                || string.IsNullOrWhiteSpace(a.Model));

            if (invalid != null)
            {
                HintText.Text = "每个 Agent 都要有名称、BaseUrl 和 Model";
                return;
            }

            int turns;
            if (!int.TryParse(TurnsBox.Text, out turns) || turns <= 0 || turns > 100)
            {
                HintText.Text = "历史轮数需为 1-100 的整数";
                return;
            }

            if (_ui.PetScale < 0.6 || _ui.PetScale > 2.0)
            {
                HintText.Text = "大小需在 0.6-2.0 之间";
                return;
            }

            if (_ui.CustomSkins != null)
            {
                if (_ui.CustomSkinLabels == null) _ui.CustomSkinLabels = new List<string>();
                for (var i = 0; i < _ui.CustomSkins.Count; i++)
                {
                    if (i >= _ui.CustomSkinLabels.Count) _ui.CustomSkinLabels.Add(_ui.CustomSkins[i] ?? string.Empty);
                    if (string.IsNullOrWhiteSpace(_ui.CustomSkinLabels[i])) _ui.CustomSkinLabels[i] = _ui.CustomSkins[i] ?? string.Empty;
                }
            }
            if (_ui.CustomCharacters != null)
            {
                if (_ui.CustomCharacterLabels == null) _ui.CustomCharacterLabels = new List<string>();
                for (var i = 0; i < _ui.CustomCharacters.Count; i++)
                {
                    if (i >= _ui.CustomCharacterLabels.Count) _ui.CustomCharacterLabels.Add(string.Empty);
                    if (string.IsNullOrWhiteSpace(_ui.CustomCharacterLabels[i]))
                        _ui.CustomCharacterLabels[i] = FriendlyCharacterLabel(_ui.CustomCharacters[i], i);
                }
            }

            try
            {
                AgentsStore.Save(new AgentsDocument
                {
                    ActiveId = _activeId,
                    MaxHistoryTurns = turns,
                    Agents = _agents,
                    Ui = _ui
                });

                Saved = true;
                Close();
            }
            catch (Exception ex)
            {
                AppLog.Error("保存 Agent 配置失败", ex);
                HintText.Text = "保存失败：" + ex.Message;
            }
        }
    }
}
