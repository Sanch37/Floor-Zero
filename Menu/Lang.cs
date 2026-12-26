using System;
using System.Collections.Generic;
using System.Globalization;
using MegaCrit.Sts2.Core.Localization;

namespace TrainingGround;

// Only mod-owned captions are translated. Display names, IDs, user text and
// formatted arguments never pass through string replacement.
internal static partial class Lang
{
    internal static string Code => Resolve(LocManager.Instance?.Language);
    private static string Resolve(string? language) => language?.ToLowerInvariant() switch
    {
        "zht" or "zh-tw" or "zh_tw" or "zh-hant" or "zh-hk" => "zht",
        null or "" or "zhs" or "zh" or "zh-cn" or "zh_cn" or "zh-hans" => "zhs",
        _ => "eng"
    };

    internal static string Text(string source)
    {
        var code = Code;
        if (code == "zhs" || !Catalog.TryGetValue(source, out var row)) return source;
        return code == "zht" ? row.Traditional : row.English;
    }

    internal static string Fmt(FormattableString value) =>
        string.Format(CultureInfo.CurrentCulture, Text(value.Format), value.GetArguments());

    // Tooltip dispatch is keyed by the original command, independent of locale.
    internal static string Source(string title)
    {
        var code = Code;
        if (code != "zhs")
            foreach (var (source, row) in Catalog)
                if (title == (code == "zht" ? row.Traditional : row.English)) return source;
        return title;
    }
}
