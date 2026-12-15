using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using KamiToolKit.Classes;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace KamiToolKit.System;

public partial class NodeBase {

    private List<PropertyInfo> taggedFields = [];

    /// <summary>
    ///     Setting these properties will prevent Load operations from setting those properties.
    /// </summary>
    /// <remarks>This only applies to the object that .Load is being called on.</remarks>
    /// <example>Setting "Position" will prevent a position value from the json from overwriting the nodes position</example>
    public virtual List<string> OnLoadOmittedProperties { get; set; } = [];

    private bool TagListGenerated { get; set; }
    private IOrderedEnumerable<PropertyInfo> OrderedPrimitives => taggedFields.OrderByDescending(property => property.PropertyType.Name);

    // 每次登入會有數十個節點各自重讀自己的 style 檔：快取檔案內容，修改時間與大小都跟記錄的一樣才沿用，
    // 所以別處改檔（例如複製角色設定，CopyTo 會保留來源的修改時間，只能判「不同」不能判「較新」）照樣讀到新內容。
    // PopulateObject 仍然逐節點照跑；Loading 那行 Debug 只在真的讀磁碟時出現。
    private readonly record struct CachedStyleFile(DateTime LastWriteTimeUtc, long Length, string Text);

    private static readonly ConcurrentDictionary<string, CachedStyleFile> StyleFileCache = new(StringComparer.OrdinalIgnoreCase);

    // 沒有完整讀進來的 style 檔：下次寫入前先另存原檔，另存不成就不寫。
    private static readonly ConcurrentDictionary<string, byte> UnreadStyleFiles = new(StringComparer.OrdinalIgnoreCase);

    /// <returns>真的寫了磁碟才回 true；內容與磁碟上的檔逐位元組相同（略過）或失敗回 false。</returns>
    public bool Save(string filePath) {
        try {
            var fileText = JsonConvert.SerializeObject(this, Formatting.Indented);

            // 與 WriteAllTextSafe(path, text) 寫出的位元組相同（UTF-8、無 BOM）。
            // 內容沒變就不寫：WriteAllBytesSafe 每次都刷進磁碟，關設定視窗時整批存檔會卡住繪圖。
            var fileBytes = Encoding.UTF8.GetBytes(fileText);
            var wrote = !FileContentEquals(filePath, fileBytes);
            if (wrote) {
                if (UnreadStyleFiles.ContainsKey(filePath)) {
                    if (File.Exists(filePath)) {
                        var backup = $"{filePath}.bad-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
                        File.Copy(filePath, backup);
                        DalamudInterface.Instance.Log.Information($"[NodeBase] 先前沒讀進來的樣式檔已另存為 {GetShortPath(backup)}，接著寫入目前的樣式。");
                    }

                    UnreadStyleFiles.TryRemove(filePath, out _);
                }

                Log.Debug($"[NodeBase] Saving {GetShortPath(filePath)}");
                FilesystemUtil.WriteAllBytesSafe(filePath, fileBytes);
            }

            var written = new FileInfo(filePath);
            if (written.Exists) {
                StyleFileCache[filePath] = new CachedStyleFile(written.LastWriteTimeUtc, written.Length, fileText);
            }
            else {
                StyleFileCache.TryRemove(filePath, out _);
            }

            return wrote;
        }
        catch (Exception e) {
            StyleFileCache.TryRemove(filePath, out _);
            Log.Exception(e);
            return false;
        }
    }

    /// <summary>磁碟上的檔與 <paramref name="bytes"/> 逐位元組相同才回 true；不存在、長度不同或讀檔失敗一律回 false（照常寫）。</summary>
    internal static bool FileContentEquals(string filePath, byte[] bytes) {
        try {
            var fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists || fileInfo.Length != bytes.Length) return false;

            return File.ReadAllBytes(fileInfo.FullName).AsSpan().SequenceEqual(bytes);
        }
        catch (Exception) {
            return false;
        }
    }

    public void Load(string filePath) {
        try {
            // 時間與大小在讀檔前取：讀的同時被改寫，下次比對就會不同而重讀。
            var fileInfo = new FileInfo(filePath);
            var exists = fileInfo.Exists;
            var lastWrite = exists ? fileInfo.LastWriteTimeUtc : default;
            var length = exists ? fileInfo.Length : -1;

            string fileData;
            if (exists && StyleFileCache.TryGetValue(filePath, out var cached) && cached.LastWriteTimeUtc == lastWrite && cached.Length == length) {
                fileData = cached.Text;
            }
            else {
                Log.Debug($"[NodeBase] Loading {GetShortPath(filePath)}");
                fileData = File.ReadAllText(filePath);
                StyleFileCache[filePath] = new CachedStyleFile(lastWrite, length, fileData);
            }
            if (OnLoadOmittedProperties.Count != 0) {
                var jObject = JObject.Parse(fileData);
                foreach (var property in OnLoadOmittedProperties) {
                    jObject.Remove(property);
                }
                fileData = jObject.ToString();
            }

            if (!fileData.IsNullOrEmpty()) {
                JsonConvert.PopulateObject(fileData, this);
                MarkDirty();
            }
        }
        catch (FileNotFoundException) {
            Log.Debug("[NodeBase] File not found, creating a new one.");
            Save(filePath);
        }
        catch (Exception e) {
            UnreadStyleFiles[filePath] = 0;
            Log.Exception(e);
        }
    }

    public void Load(NodeBase otherNode, params string[] omittedProperties) {
        var serializedOther = JsonConvert.SerializeObject(otherNode, Formatting.Indented);
        var reserialized = (JObject?)JsonConvert.DeserializeObject(serializedOther);
        if (reserialized is not null) {
            foreach (var property in omittedProperties) {
                reserialized.Remove(property);
            }

            JsonConvert.PopulateObject(reserialized.ToString(), this);
        }
    }

    private string GetShortPath(string filePath) {
        var pluginDirectoryPath = DalamudInterface.Instance.PluginInterface.ConfigDirectory.FullName;

        if (filePath.StartsWith(pluginDirectoryPath, StringComparison.OrdinalIgnoreCase)) {
            return filePath[pluginDirectoryPath.Length..].TrimStart(Path.DirectorySeparatorChar);
        }

        return filePath;
    }

    private void DrawTaggedFields() {
        foreach (var primitive in OrderedPrimitives) {
            DrawConfigForType(primitive);
        }
    }

    private void GenerateTypeList(Type type) {
        foreach (var memberInfo in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) {
            if (memberInfo is not { MemberType: MemberTypes.Field or MemberTypes.Property }) continue;
            if (!memberInfo.GetCustomAttributesData().Any(attribute => attribute.AttributeType == typeof(JsonPropertyAttribute))) continue;

            taggedFields.Add(memberInfo);
        }
    }

    private void GeneratePropertyList() {
        var stopWatch = Stopwatch.StartNew();

        if (!TagListGenerated) {
            GenerateTypeList(GetType());
            TagListGenerated = true;
            Log.Debug($"Attribute Tree Generated in {stopWatch.Elapsed}");
        }
    }

    private void DrawConfigForType(PropertyInfo info) {
        ImGui.TableNextColumn();
        ImGui.Text(info.Name);

        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);

        if (info.PropertyType == typeof(Vector4)) {
            var value = (Vector4)info.GetValue(this)!;
            if (ImGui.ColorEdit4($"##{info.Name}", ref value, ImGuiColorEditFlags.AlphaPreviewHalf)) {
                info.SetValue(this, value);
            }
        }
        else if (info.PropertyType == typeof(Vector3)) {
            var value = (Vector3)info.GetValue(this)!;
            if (ImGui.ColorEdit3($"##{info.Name}", ref value, ImGuiColorEditFlags.AlphaPreviewHalf)) {
                info.SetValue(this, value);
            }
        }
        else if (info.PropertyType == typeof(Vector2)) {
            var value = (Vector2)info.GetValue(this)!;
            if (ImGui.InputFloat2($"##{info.Name}", ref value)) {
                info.SetValue(this, value);
            }
        }
        else if (info.PropertyType == typeof(float)) {
            var value = (float)info.GetValue(this)!;
            if (ImGui.InputFloat($"##{info.Name}", ref value)) {
                info.SetValue(this, value);
            }
        }
        else if (info.PropertyType == typeof(bool)) {
            var value = (bool)info.GetValue(this)!;
            if (ImGui.Checkbox($"##{info.Name}", ref value)) {
                info.SetValue(this, value);
            }
        }
        else if (info.PropertyType == typeof(uint)) {
            var value = Convert.ToInt32(info.GetValue(this)!);
            if (ImGui.InputInt($"##{info.Name}", ref value)) {
                info.SetValue(this, (uint)value);
            }
        }
        else if (info.PropertyType.IsEnum) {
            var hasFlags = info.PropertyType.GetCustomAttribute<FlagsAttribute>() != null;

            var value = (Enum)info.GetValue(this)!;
            if (ComboHelper.EnumCombo($"##{info.Name}", ref value, hasFlags)) {
                info.SetValue(this, value);
            }
        }
        else if (info.PropertyType == typeof(string)) {
            var standardHeight = ImGuiHelpers.GetButtonSize("A").Y;

            var value = (string)info.GetValue(this)!;
            if (ImGui.InputTextMultiline($"##{info.Name}", ref value, 2000, ImGui.GetContentRegionAvail() with {
                    Y = standardHeight * 2.0f,
                })) {
                info.SetValue(this, value);
            }
        }
        else if (info.PropertyType == typeof(Spacing)) {
            var rawValue = (Spacing)info.GetValue(this)!;
            Vector4 vector = rawValue;

            if (ImGui.InputFloat4($"##{info.Name}", ref vector)) {
                Spacing spacing = vector;
                info.SetValue(this, spacing);
            }
        }
        else {
            using (ImRaii.PushColor(ImGuiCol.Text, KnownColor.Orange.Vector())) {
                ImGui.Text($"Undefined Property Type: {info.PropertyType} {info.Name}");
            }
        }
    }

    public virtual void DrawConfig() {
        GeneratePropertyList();

        using var table = ImRaii.Table("basic_property_table", 2);
        if (table) {

            ImGui.TableSetupColumn("##label", ImGuiTableColumnFlags.WidthStretch, 1.0f);
            ImGui.TableSetupColumn("##configuration", ImGuiTableColumnFlags.WidthStretch, 2.0f);

            ImGui.TableNextRow();

            DrawTaggedFields();
        }
    }
}
