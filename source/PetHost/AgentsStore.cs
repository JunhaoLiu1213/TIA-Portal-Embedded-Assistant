using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace TiaAssistant.AddIn
{
    [DataContract]
    public sealed class UiSettings
    {
        [DataMember(Order = 1, Name = "bubbleEnabled")]
        public bool BubbleEnabled { get; set; } = true;

        [DataMember(Order = 2, Name = "petScale")]
        public double PetScale { get; set; } = 1.0;

        [DataMember(Order = 3, Name = "snapEnabled")]
        public bool SnapEnabled { get; set; } = true;

        [DataMember(Order = 4, Name = "hideMenuButton")]
        public bool HideMenuButton { get; set; }

        [DataMember(Order = 5, Name = "scrollGapPx")]
        public int ScrollGapPx { get; set; }

        [DataMember(Order = 6, Name = "character")]
        public string Character { get; set; } = "whale";

        [DataMember(Order = 7, Name = "chatWidth")]
        public double ChatWidth { get; set; } = 396;

        [DataMember(Order = 8, Name = "chatHeight")]
        public double ChatHeight { get; set; } = 248;

        [DataMember(Order = 9, Name = "customCharacters")]
        public List<string> CustomCharacters { get; set; } = new List<string>();

        [DataMember(Order = 10, Name = "clickSound")]
        public string ClickSound { get; set; } = "default";

        [DataMember(Order = 11, Name = "customSounds")]
        public List<string> CustomSounds { get; set; } = new List<string>();

        [DataMember(Order = 12, Name = "dynamicSkin")]
        public string DynamicSkin { get; set; } = "xiaobo";

        [DataMember(Order = 13, Name = "customSkins")]
        public List<string> CustomSkins { get; set; } = new List<string>();

        /// <summary>已执行的默认皮肤迁移版本；0=旧配置（默认蓝发桌宠），1=小博为新默认。</summary>
        [DataMember(Order = 15, Name = "skinDefaultsVersion")]
        public int? SkinDefaultsVersion { get; set; }

        /// <summary>与 CustomSkins 同下标的自定义皮肤显示名；没填时回退到文件夹名。名字用 UTF-8 保存，可改成中文。</summary>
        [DataMember(Order = 16, Name = "customSkinLabels")]
        public List<string> CustomSkinLabels { get; set; } = new List<string>();

        /// <summary>与 CustomCharacters 同下标的自定义角色显示名；不改图片文件，只改界面显示名（UTF-8）。</summary>
        [DataMember(Order = 17, Name = "customCharacterLabels")]
        public List<string> CustomCharacterLabels { get; set; } = new List<string>();

        public UiSettings Clone()
        {
            return new UiSettings
            {
                BubbleEnabled = BubbleEnabled,
                PetScale = PetScale,
                SnapEnabled = SnapEnabled,
                HideMenuButton = HideMenuButton,
                ScrollGapPx = ScrollGapPx,
                Character = Character,
                ChatWidth = ChatWidth,
                ChatHeight = ChatHeight,
                CustomCharacters = CustomCharacters == null
                    ? new List<string>()
                    : new List<string>(CustomCharacters),
                ClickSound = ClickSound,
                CustomSounds = CustomSounds == null
                    ? new List<string>()
                    : new List<string>(CustomSounds),
                DynamicSkin = DynamicSkin,
                CustomSkins = CustomSkins == null
                    ? new List<string>()
                    : new List<string>(CustomSkins),
                SkinDefaultsVersion = SkinDefaultsVersion,
                CustomSkinLabels = CustomSkinLabels == null
                    ? new List<string>()
                    : new List<string>(CustomSkinLabels),
                CustomCharacterLabels = CustomCharacterLabels == null
                    ? new List<string>()
                    : new List<string>(CustomCharacterLabels)
            };
        }
    }

    [DataContract]
    public sealed class AgentsDocument
    {
        [DataMember(Order = 1, Name = "activeId")]
        public string ActiveId { get; set; }

        [DataMember(Order = 2, Name = "maxHistoryTurns")]
        public int MaxHistoryTurns { get; set; }

        [DataMember(Order = 3, Name = "agents")]
        public List<AgentConfig> Agents { get; set; }

        [DataMember(Order = 4, Name = "ui")]
        public UiSettings Ui { get; set; }
    }

    [DataContract]
    internal sealed class LegacyAiConfig
    {
        [DataMember(Name = "baseUrl")]
        public string BaseUrl { get; set; }

        [DataMember(Name = "apiKey")]
        public string ApiKey { get; set; }

        [DataMember(Name = "model")]
        public string Model { get; set; }
    }

    internal static class AgentsStore
    {
        public const string DefaultSystemPrompt =
            "你是西门子 TIA Portal（博途）里的 PLC 编程学习助手。回答要短，中文，一次只推进一小步；" +
            "引导学习者自己想清楚，而不是直接给答案。涉及梯形图时用文字描述网络与逻辑关系。";

        private static readonly object SyncRoot = new object();
        private static AgentsDocument _current;

        public static AgentsDocument Current
        {
            get
            {
                lock (SyncRoot)
                {
                    if (_current == null)
                    {
                        _current = LoadOrCreate();
                    }

                    return _current;
                }
            }
        }

        public static AgentConfig Active => Find(Current.ActiveId) ?? Current.Agents.FirstOrDefault();

        public static AgentConfig Find(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            return Current.Agents.FirstOrDefault(a =>
                string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
        }

        public static void Reload()
        {
            lock (SyncRoot)
            {
                _current = LoadOrCreate();
            }
        }

        public static void Save(AgentsDocument document)
        {
            if (document == null)
            {
                throw new ArgumentNullException(nameof(document));
            }

            if (document.Agents == null || document.Agents.Count == 0)
            {
                throw new InvalidOperationException("至少需要保留一个 Agent。");
            }

            if (document.MaxHistoryTurns <= 0)
            {
                document.MaxHistoryTurns = 12;
            }

            if (document.Ui == null)
            {
                document.Ui = new UiSettings();
            }

            foreach (var agent in document.Agents)
            {
                if (string.IsNullOrWhiteSpace(agent.Id))
                {
                    agent.Id = Guid.NewGuid().ToString("N");
                }

                if (string.IsNullOrWhiteSpace(agent.Name))
                {
                    agent.Name = "未命名 Agent";
                }

                if (string.IsNullOrWhiteSpace(agent.Kind))
                {
                    agent.Kind = "openai";
                }

                if (string.IsNullOrWhiteSpace(agent.SystemPrompt))
                {
                    agent.SystemPrompt = DefaultSystemPrompt;
                }
            }

            if (string.IsNullOrWhiteSpace(document.ActiveId)
                || document.Agents.All(a => !string.Equals(a.Id, document.ActiveId, StringComparison.OrdinalIgnoreCase)))
            {
                document.ActiveId = document.Agents[0].Id;
            }

            AppPaths.Ensure();
            var json = Json.Write(document);
            var temp = AppPaths.AgentsFile + ".tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(false));

            if (File.Exists(AppPaths.AgentsFile))
            {
                File.Replace(temp, AppPaths.AgentsFile, null);
            }
            else
            {
                File.Move(temp, AppPaths.AgentsFile);
            }

            lock (SyncRoot)
            {
                _current = document;
            }
        }

        public static void EnsureDefault()
        {
            var current = Current;
            if (current.Agents == null || current.Agents.Count == 0)
            {
                throw new InvalidOperationException("Agent 配置为空。");
            }
        }

        private static AgentsDocument LoadOrCreate()
        {
            try
            {
                AppPaths.Ensure();
                if (File.Exists(AppPaths.AgentsFile))
                {
                    var json = File.ReadAllText(AppPaths.AgentsFile, Encoding.UTF8);
                    var doc = Json.Read<AgentsDocument>(json);
                    if (doc != null && doc.Agents != null && doc.Agents.Count > 0)
                    {
                        if (doc.MaxHistoryTurns <= 0)
                        {
                            doc.MaxHistoryTurns = 12;
                        }

                        if (doc.Ui == null)
                        {
                            doc.Ui = new UiSettings();
                        }

                        var uiMigrated = false;
                        if (!doc.Ui.SkinDefaultsVersion.HasValue || doc.Ui.SkinDefaultsVersion.Value < 1)
                        {
                            // 旧默认是蓝发桌宠（bluepet）或未设置；升级后一次性切到小博。
                            // 用户自己导入的自定义皮肤保留不动；切回蓝发后保存的版本号已是 1，不会再迁回。
                            if (string.IsNullOrWhiteSpace(doc.Ui.DynamicSkin)
                                || string.Equals(doc.Ui.DynamicSkin.Trim(), "bluepet", StringComparison.OrdinalIgnoreCase))
                            {
                                doc.Ui.DynamicSkin = "xiaobo";
                            }
                            doc.Ui.SkinDefaultsVersion = 1;
                            uiMigrated = true;
                        }
                        if (doc.Ui.CustomSkinLabels == null)
                        {
                            doc.Ui.CustomSkinLabels = new List<string>();
                        }
                        if (doc.Ui.CustomCharacterLabels == null)
                        {
                            doc.Ui.CustomCharacterLabels = new List<string>();
                        }
                        if (uiMigrated)
                        {
                            try { Save(doc); }
                            catch (Exception ex) { AppLog.Error("保存默认皮肤迁移失败", ex); }
                        }

                        return doc;
                    }
                }

                var migrated = MigrateLegacy();
                Save(migrated);
                return migrated;
            }
            catch (Exception ex)
            {
                AppLog.Error("读取 agents.json 失败，使用默认配置", ex);
                var fallback = CreateDefault();
                _current = fallback;
                return fallback;
            }
        }

        private static AgentsDocument MigrateLegacy()
        {
            var agent = new AgentConfig
            {
                Id = "default",
                Name = "博途学习助手",
                Kind = "openai",
                BaseUrl = "https://api.openai.com/v1",
                ApiKey = string.Empty,
                Model = "gpt-4o-mini",
                SystemPrompt = DefaultSystemPrompt
            };

            try
            {
                if (File.Exists(AppPaths.LegacyConfigFile))
                {
                    var json = File.ReadAllText(AppPaths.LegacyConfigFile, Encoding.UTF8);
                    var legacy = Json.Read<LegacyAiConfig>(json);
                    if (legacy != null)
                    {
                        if (!string.IsNullOrWhiteSpace(legacy.BaseUrl))
                        {
                            agent.BaseUrl = legacy.BaseUrl;
                        }

                        if (!string.IsNullOrWhiteSpace(legacy.ApiKey))
                        {
                            agent.ApiKey = legacy.ApiKey;
                        }

                        if (!string.IsNullOrWhiteSpace(legacy.Model))
                        {
                            agent.Model = legacy.Model;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("迁移旧 ai-config.json 失败", ex);
            }

            return new AgentsDocument
            {
                ActiveId = agent.Id,
                MaxHistoryTurns = 12,
                Agents = new List<AgentConfig> { agent },
                Ui = new UiSettings()
            };
        }

        private static AgentsDocument CreateDefault()
        {
            return new AgentsDocument
            {
                ActiveId = "default",
                MaxHistoryTurns = 12,
                Ui = new UiSettings(),
                Agents = new List<AgentConfig>
                {
                    new AgentConfig
                    {
                        Id = "default",
                        Name = "博途学习助手",
                        Kind = "openai",
                        BaseUrl = "https://api.openai.com/v1",
                        ApiKey = string.Empty,
                        Model = "gpt-4o-mini",
                        SystemPrompt = DefaultSystemPrompt
                    }
                }
            };
        }

    }
}
