using System.Text;
using System.Text.Json;

namespace BlazorTools.Client.Utils;

/// <summary>JsonPropertyName 标注策略。</summary>
public enum JsonNameStyle
{
    /// <summary>从不标注（成员名与 JSON key 不一致时也硬映射）。</summary>
    Never,

    /// <summary>仅在成员名与 JSON key 不一致时标注。</summary>
    WhenDifferent,

    /// <summary>每个成员都标注。</summary>
    Always
}

/// <summary>生成选项：根类名 / 命名空间 / 成员与集合形态 / 标注与可空口径。</summary>
/// <param name="RootName">根类名（顶层是数组时作为元素类名）。</param>
/// <param name="Namespace">命名空间，留空则不生成 namespace 块。</param>
/// <param name="UseFields">true 生成字段（public T X;），false 生成属性（{ get; set; }）。</param>
/// <param name="UseArrayType">true 集合用 T[]，false 用 List&lt;T&gt;。</param>
/// <param name="NameStyle">JsonPropertyName 标注策略。</param>
/// <param name="NullableRefs">是否给引用类型加 ?（面向开启了可空上下文的项目）。</param>
public sealed record CSharpGenOptions(
    string RootName = "Root",
    string Namespace = "",
    bool UseFields = false,
    bool UseArrayType = false,
    JsonNameStyle NameStyle = JsonNameStyle.WhenDifferent,
    bool NullableRefs = true);

/// <summary>生成结果：代码文本 + 顶层类型 + 统计 + 错误 + 提醒。</summary>
public sealed record CSharpGenResult(
    string Code,
    string RootType,
    int ClassCount,
    int PropertyCount,
    string? Error,
    IReadOnlyList<string> Warnings)
{
    public bool Ok => Error is null;

    public static CSharpGenResult Fail(string error) => new("", "", 0, 0, error, Array.Empty<string>());
}

/// <summary>
/// 把 JSON 文本生成为 C# 类定义（纯函数，不依赖 UI，便于单独验证）。
/// 口径：对象 → class；对象数组 → 元素建类 + List/数组容器；
/// 整数按 int / long 自动收缩，带小数点或指数 → double；
/// 样本里为 null、或对象数组里个别元素缺该字段的成员按可空处理；
/// key 与成员名不一致时用 [JsonPropertyName] 保住原名。
/// </summary>
public static class JsonToCSharpGenerator
{
    private enum Kind { Null, Bool, Int, Float, String, Object, Array, Mixed }

    /// <summary>推断出的类型节点。合并样本时会被就地累积。</summary>
    private sealed class TypeInfo
    {
        public Kind Kind;
        public bool Nullable;
        public long? Min;
        public long? Max;
        public List<PropEntry> Props = new();
        public TypeInfo? Item;
    }

    private sealed class PropEntry
    {
        public PropEntry(string key, TypeInfo type)
        {
            Key = key;
            Type = type;
        }

        public string Key { get; }
        public TypeInfo Type { get; set; }
    }

    private sealed class PropRow
    {
        public PropRow(string jsonKey, string name, string typeText, bool needAttr)
        {
            JsonKey = jsonKey;
            Name = name;
            TypeText = typeText;
            NeedAttr = needAttr;
        }

        public string JsonKey { get; }
        public string Name { get; }
        public string TypeText { get; }
        public bool NeedAttr { get; }
    }

    private sealed class ClassDef
    {
        public ClassDef(string name) => Name = name;

        public string Name { get; }
        public List<PropRow> Props { get; } = new();
    }

    /// <summary>生成 C# 类定义。</summary>
    /// <param name="json">JSON 文本。</param>
    /// <param name="options">生成选项；为 null 时用默认值。</param>
    public static CSharpGenResult Generate(string? json, CSharpGenOptions? options = null)
    {
        var opt = options ?? new CSharpGenOptions();
        var src = (json ?? "").Trim();
        if (src.Length == 0)
        {
            return CSharpGenResult.Fail("内容为空，先贴一段 JSON 进来。");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(src, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            return CSharpGenResult.Fail("JSON 解析失败：" + Describe(ex));
        }

        using (doc)
        {
            var warnings = new List<string>();
            var root = Build(doc.RootElement, warnings);
            var ctx = new EmitContext(opt, warnings);

            ClassDef rootDef;
            string rootType;

            if (root.Kind == Kind.Object)
            {
                rootDef = ctx.NewClass(root, Identifier(opt.RootName, "Root"));
                rootType = rootDef.Name;
            }
            else if (root.Kind == Kind.Array && root.Item?.Kind == Kind.Object)
            {
                rootDef = ctx.NewClass(root.Item!, Singular(Identifier(opt.RootName, "Root")));
                rootType = ctx.Container(rootDef.Name) + (opt.NullableRefs ? "?" : "");
                warnings.Add($"顶层是数组，已按元素建类；顶层类型为 {rootType}。");
            }
            else if (root.Kind == Kind.Array)
            {
                return CSharpGenResult.Fail(
                    "顶层是基本类型数组（元素为 " + KindText(root.Item!) + "），没有字段可建类；"
                    + "生成 class 需要 JSON 顶层为对象，或对象数组。");
            }
            else
            {
                return CSharpGenResult.Fail(
                    "顶层是 " + KindText(root) + "，生成 class 需要 JSON 顶层为对象，或对象数组。");
            }

            ctx.Flush();

            if (ctx.HasUnmappedMember)
            {
                Warn(warnings, "「不标注」模式下有成员名与 JSON key 不一致，"
                               + "System.Text.Json 默认区分大小写，反序列化可能取不到值；建议切回「按需」标注。");
            }

            var code = Emit(opt, ctx.Classes, ctx.PropCount, rootDef.Name, rootType);
            return new CSharpGenResult(code, rootType, ctx.Classes.Count, ctx.PropCount, null, warnings);
        }
    }

    // ---------------- 样本 → 类型树 ----------------

    private static TypeInfo Build(JsonElement el, List<string> warnings)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var info = new TypeInfo { Kind = Kind.Object };
                foreach (var p in el.EnumerateObject())
                {
                    var child = Build(p.Value, warnings);
                    // 同一对象里重复的 key：JSON 允许，按出现顺序合并类型
                    int at = info.Props.FindIndex(x => string.Equals(x.Key, p.Name, StringComparison.Ordinal));
                    if (at >= 0)
                    {
                        info.Props[at] = new PropEntry(p.Name, Merge(info.Props[at].Type, child, warnings));
                    }
                    else
                    {
                        info.Props.Add(new PropEntry(p.Name, child));
                    }
                }
                return info;
            }

            case JsonValueKind.Array:
            {
                var info = new TypeInfo { Kind = Kind.Array };
                foreach (var item in el.EnumerateArray())
                {
                    var t = Build(item, warnings);
                    info.Item = info.Item is null ? t : Merge(info.Item, t, warnings);
                }
                // 空数组推断不出元素类型，交给 object 兜底
                info.Item ??= new TypeInfo { Kind = Kind.Null, Nullable = true };
                return info;
            }

            case JsonValueKind.String:
                return new TypeInfo { Kind = Kind.String };

            case JsonValueKind.True:
            case JsonValueKind.False:
                return new TypeInfo { Kind = Kind.Bool };

            case JsonValueKind.Number:
            {
                if (el.TryGetInt64(out long l))
                {
                    return new TypeInfo { Kind = Kind.Int, Min = l, Max = l };
                }

                var raw = el.GetRawText();
                if (raw.IndexOf('.') < 0 && raw.IndexOf('e') < 0 && raw.IndexOf('E') < 0)
                {
                    Warn(warnings, "存在超出 long 范围的整数，已按 double 处理，可能丢精度。");
                }
                return new TypeInfo { Kind = Kind.Float };
            }

            case JsonValueKind.Null:
                return new TypeInfo { Kind = Kind.Null, Nullable = true };

            default:
                return new TypeInfo { Kind = Kind.Mixed };
        }
    }

    /// <summary>合并两份样本的推断结果：数值升格、对象并字段、数组并元素、null 只记可空。</summary>
    private static TypeInfo Merge(TypeInfo a, TypeInfo b, List<string> warnings)
    {
        if (a.Kind == Kind.Null && b.Kind == Kind.Null)
        {
            return new TypeInfo { Kind = Kind.Null, Nullable = true };
        }
        if (a.Kind == Kind.Null)
        {
            b.Nullable = true;
            return b;
        }
        if (b.Kind == Kind.Null)
        {
            a.Nullable = true;
            return a;
        }

        if (a.Kind == Kind.Mixed || b.Kind == Kind.Mixed)
        {
            return new TypeInfo { Kind = Kind.Mixed, Nullable = a.Nullable || b.Nullable };
        }

        if (a.Kind != b.Kind)
        {
            bool numA = a.Kind is Kind.Int or Kind.Float;
            bool numB = b.Kind is Kind.Int or Kind.Float;
            if (numA && numB)
            {
                return new TypeInfo { Kind = Kind.Float, Nullable = a.Nullable || b.Nullable };
            }

            Warn(warnings, "同一字段在不同样本里类型不同（如字符串与数字），已按 object 处理。");
            return new TypeInfo { Kind = Kind.Mixed, Nullable = a.Nullable || b.Nullable };
        }

        switch (a.Kind)
        {
            case Kind.Int:
                // 取并集区间，后面据此决定 int 还是 long
                a.Min = Math.Min(a.Min ?? long.MaxValue, b.Min ?? long.MaxValue);
                a.Max = Math.Max(a.Max ?? long.MinValue, b.Max ?? long.MinValue);
                a.Nullable |= b.Nullable;
                return a;

            case Kind.Object:
                return MergeObject(a, b, warnings);

            case Kind.Array:
                a.Item = a.Item is null ? b.Item : b.Item is null ? a.Item : Merge(a.Item, b.Item, warnings);
                a.Nullable |= b.Nullable;
                return a;

            default: // Bool / Float / String
                a.Nullable |= b.Nullable;
                return a;
        }
    }

    private static TypeInfo MergeObject(TypeInfo a, TypeInfo b, List<string> warnings)
    {
        a.Nullable |= b.Nullable;
        var merged = new List<PropEntry>(a.Props.Count + b.Props.Count);

        // 只有一侧出现的字段 = 对象数组里部分元素没有它，按可空处理
        foreach (var pa in a.Props)
        {
            int at = b.Props.FindIndex(x => string.Equals(x.Key, pa.Key, StringComparison.Ordinal));
            if (at < 0)
            {
                pa.Type.Nullable = true;
                merged.Add(pa);
            }
            else
            {
                merged.Add(new PropEntry(pa.Key, Merge(pa.Type, b.Props[at].Type, warnings)));
            }
        }

        foreach (var pb in b.Props)
        {
            if (a.Props.Exists(x => string.Equals(x.Key, pb.Key, StringComparison.Ordinal)))
            {
                continue;
            }
            pb.Type.Nullable = true;
            merged.Add(pb);
        }

        a.Props = merged;
        return a;
    }

    // ---------------- 类型树 → 类定义 ----------------

    /// <summary>登记类、把成员填进类定义，并负责类名 / 成员名去重。</summary>
    private sealed class EmitContext
    {
        private readonly CSharpGenOptions opt;
        private readonly List<string> warnings;
        private readonly HashSet<string> classNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<(TypeInfo Info, ClassDef Def)> pending = new();

        public EmitContext(CSharpGenOptions opt, List<string> warnings)
        {
            this.opt = opt;
            this.warnings = warnings;
        }

        public List<ClassDef> Classes { get; } = new();

        public int PropCount { get; private set; }

        /// <summary>「不标注」模式下是否出现过名与 key 不一致的成员（用于给一条提醒）。</summary>
        public bool HasUnmappedMember { get; private set; }

        /// <summary>登记一个类并排队填充成员（先登记，保证父类排在子类前）。</summary>
        public ClassDef NewClass(TypeInfo info, string preferred)
        {
            var def = new ClassDef(UniqueClassName(preferred));
            Classes.Add(def);
            pending.Enqueue((info, def));
            return def;
        }

        public string Container(string inner) => opt.UseArrayType ? inner + "[]" : "List<" + inner + ">";

        /// <summary>把队列里的类逐个填好成员（填充过程中还会登记新的子类）。</summary>
        public void Flush()
        {
            while (pending.Count > 0)
            {
                var (info, def) = pending.Dequeue();
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var p in info.Props)
                {
                    var name = UniqueMemberName(Identifier(p.Key, "Field"), used);

                    // C# 不允许成员与所在类同名（CS0542）
                    if (string.Equals(name, def.Name, StringComparison.Ordinal))
                    {
                        name = UniqueMemberName(def.Name + "2", used);
                    }

                    var typeText = TypeText(p.Type, name);
                    bool needAttr = opt.NameStyle == JsonNameStyle.Always
                                    || (opt.NameStyle == JsonNameStyle.WhenDifferent && name != p.Key);
                    if (!needAttr && !string.Equals(name, p.Key, StringComparison.Ordinal))
                    {
                        HasUnmappedMember = true;
                    }
                    def.Props.Add(new PropRow(p.Key, name, typeText, needAttr));
                    PropCount++;
                }
            }
        }

        private string UniqueClassName(string preferred)
        {
            var basename = preferred.Length == 0 ? "Item" : preferred;
            var name = basename;
            int n = 2;
            while (!classNames.Add(name))
            {
                name = basename + n;
                n++;
            }
            return name;
        }

        private static string UniqueMemberName(string preferred, HashSet<string> used)
        {
            var name = preferred;
            int n = 2;
            while (!used.Add(name))
            {
                name = preferred + n;
                n++;
            }
            return name;
        }

        private string TypeText(TypeInfo t, string hint)
        {
            switch (t.Kind)
            {
                case Kind.Object:
                    return NewClass(t, hint).Name + OptQ();

                case Kind.Array:
                    return Container(ItemText(t.Item, hint)) + OptQ();

                case Kind.Int:
                    return (FitsInt32(t) ? "int" : "long") + ValueQ(t.Nullable);

                case Kind.Float:
                    return "double" + ValueQ(t.Nullable);

                case Kind.Bool:
                    return "bool" + ValueQ(t.Nullable);

                case Kind.String:
                    return "string" + OptQ();

                default:
                    return "object" + OptQ();
            }
        }

        /// <summary>集合元素类型：不带可空标注（容器本身才标可空）。</summary>
        private string ItemText(TypeInfo? item, string hint)
        {
            if (item is null || item.Kind == Kind.Null)
            {
                Warn(warnings, "空数组推断不出元素类型，已按 object 处理。");
                return "object";
            }

            switch (item.Kind)
            {
                case Kind.Object:
                    return NewClass(item, Singular(hint)).Name;

                case Kind.Array:
                    return Container(ItemText(item.Item, hint));

                case Kind.Int:
                    return FitsInt32(item) ? "int" : "long";

                case Kind.Float:
                    return "double";

                case Kind.Bool:
                    return "bool";

                case Kind.String:
                    return "string";

                default:
                    Warn(warnings, "数组元素类型不一致，已按 object 处理。");
                    return "object";
            }
        }

        // 引用类型：开了「可空标注」才加 ?，否则整份代码不出现可空引用注解
        private string OptQ() => opt.NullableRefs ? "?" : "";

        // 值类型：只有样本里真的出现过 null 才加 ?
        private string ValueQ(bool nullable) => nullable ? "?" : "";
    }

    private static bool FitsInt32(TypeInfo t) =>
        t.Min.HasValue && t.Min.Value >= int.MinValue && t.Max.HasValue && t.Max.Value <= int.MaxValue;

    // ---------------- 类定义 → 代码文本 ----------------

    private static string Emit(CSharpGenOptions opt, List<ClassDef> classes, int propCount, string rootName, string rootType)
    {
        bool needAttr = classes.Exists(c => c.Props.Exists(p => p.NeedAttr));
        bool needList = classes.Exists(c => c.Props.Exists(p => p.TypeText.Contains("List<", StringComparison.Ordinal)));
        var ns = NormalizeNamespace(opt.Namespace);

        var sb = new StringBuilder();
        sb.Append("// ===================== BlazorTools · JSON 转 C# 类 =====================\n");
        sb.Append("// 根类 ").Append(rootName);
        if (!string.Equals(rootType.TrimEnd('?'), rootName, StringComparison.Ordinal))
        {
            sb.Append(" · 顶层类型 ").Append(rootType);
        }
        sb.Append(" · ").Append(classes.Count).Append(" 个类 / ").Append(propCount).Append(" 个属性\n");
        sb.Append('\n');

        if (needList)
        {
            sb.Append("using System.Collections.Generic;\n");
        }
        if (needAttr)
        {
            sb.Append("using System.Text.Json.Serialization;\n");
        }
        if (needList || needAttr)
        {
            sb.Append('\n');
        }

        if (ns.Length > 0)
        {
            sb.Append("namespace ").Append(ns).Append(";\n\n");
        }

        foreach (var c in classes)
        {
            sb.Append("public class ").Append(c.Name).Append('\n');
            sb.Append("{\n");
            foreach (var p in c.Props)
            {
                if (p.NeedAttr)
                {
                    sb.Append("    [JsonPropertyName(\"").Append(EscapeLiteral(p.JsonKey)).Append("\")]\n");
                }
                sb.Append("    public ").Append(p.TypeText).Append(' ').Append(p.Name);
                sb.Append(opt.UseFields ? ";\n" : " { get; set; }\n");
            }
            sb.Append("}\n\n");
        }

        return sb.ToString().TrimEnd('\n') + "\n";
    }

    // ---------------- 命名与文本工具 ----------------

    /// <summary>把 JSON key 转成合法 C# 标识符：分隔符后的首字母大写，分隔符与非法字符丢弃。</summary>
    private static string Identifier(string raw, string fallback)
    {
        var sb = new StringBuilder((raw ?? "").Length + 1);
        bool upperNext = true;

        foreach (var ch in raw ?? "")
        {
            // 下划线按分隔符处理：user_name → UserName（而不是 User_name）
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(upperNext && char.IsLetter(ch) ? char.ToUpperInvariant(ch) : ch);
                upperNext = false;
            }
            else
            {
                upperNext = true;
            }
        }

        var s = sb.ToString();
        if (s.Length == 0)
        {
            return fallback;
        }
        // 数字开头不合法，前缀下划线（"1st" → "_1st"）
        return char.IsDigit(s[0]) ? "_" + s : s;
    }

    /// <summary>类名的朴素单数化：Users → User，Items → Item，Status / Address 保持原样。</summary>
    private static string Singular(string s)
    {
        if (s.Length < 4)
        {
            return s;
        }
        if (s.EndsWith("ies", StringComparison.OrdinalIgnoreCase))
        {
            return s[..^3] + "y";
        }
        if (s.EndsWith("ses", StringComparison.OrdinalIgnoreCase) ||
            s.EndsWith("xes", StringComparison.OrdinalIgnoreCase) ||
            s.EndsWith("zes", StringComparison.OrdinalIgnoreCase) ||
            s.EndsWith("ches", StringComparison.OrdinalIgnoreCase) ||
            s.EndsWith("shes", StringComparison.OrdinalIgnoreCase))
        {
            return s[..^2];
        }
        if (s.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
            !s.EndsWith("ss", StringComparison.OrdinalIgnoreCase) &&
            !s.EndsWith("us", StringComparison.OrdinalIgnoreCase) &&
            !s.EndsWith("is", StringComparison.OrdinalIgnoreCase) &&
            !s.EndsWith("os", StringComparison.OrdinalIgnoreCase))
        {
            return s[..^1];
        }
        return s;
    }

    private static string NormalizeNamespace(string raw)
    {
        var parts = (raw ?? "").Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ok = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            var id = Identifier(part, "");
            if (id.Length > 0)
            {
                ok.Add(id);
            }
        }
        return string.Join('.', ok);
    }

    /// <summary>把 key 塞进字符串字面量：转义反斜杠与引号。</summary>
    private static string EscapeLiteral(string? raw) =>
        (raw ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

    /// <summary>把 JsonException 拆成「第几行第几列 + 细节」。
    /// 注意：项目开了 UseSystemResourceKeys，异常文案会被裁成资源键（如
    /// ExpectedStartOfPropertyNotFound），所以这里带上通用原因，别让用户只看到一串英文键。</summary>
    private static string Describe(JsonException ex)
    {
        var raw = ex.Message;
        int cut = raw.IndexOf(" LineNumber:", StringComparison.Ordinal);
        if (cut > 0)
        {
            raw = raw[..cut].TrimEnd();
        }

        var detail = raw.Split(',')[0].Trim();
        if (ex.LineNumber is long line)
        {
            long col = (ex.BytePositionInLine ?? 0) + 1;
            return $"第 {line + 1} 行第 {col} 列附近（{detail}）。"
                   + "常见原因：逗号多余或缺失、引号或括号没有配对。";
        }

        return detail;
    }

    private static string KindText(TypeInfo t) => t.Kind switch
    {
        Kind.Null => "null",
        Kind.Bool => "布尔值",
        Kind.Int or Kind.Float => "数字",
        Kind.String => "字符串",
        Kind.Array => "数组",
        _ => "未知类型"
    };

    private static void Warn(List<string> warnings, string message)
    {
        if (!warnings.Contains(message))
        {
            warnings.Add(message);
        }
    }
}
