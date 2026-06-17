using System;
using System.Collections.Generic;
using MegaCrit.Sts2.Core.Localization;

namespace Sts2BigDeckPerf.Localization;

/// <summary>
/// Minimal in-code localization, following the STS2 sister-mod convention: resolve the
/// current language via <see cref="LocManager"/> (3-letter codes: eng/kor/jpn/…) and look up
/// the string from a per-language table, falling back to English then to the raw key.
/// </summary>
internal static class Strings
{
    public static string Get(string key)
    {
        string lang = CurrentLanguage();
        if (Tables.TryGetValue(lang, out var table) && table.TryGetValue(key, out var value))
            return value;
        if (Tables.TryGetValue("ENG", out var eng) && eng.TryGetValue(key, out var engValue))
            return engValue;
        return key;
    }

    private static string CurrentLanguage()
    {
        try { return (LocManager.Instance?.Language ?? "ENG").ToUpperInvariant(); }
        catch { return "ENG"; }
    }

    // STS2's 14 supported languages: eng zhs deu esp fra ita jpn kor pol ptb rus spa tha tur.
    private static readonly Dictionary<string, Dictionary<string, string>> Tables =
        new(StringComparer.OrdinalIgnoreCase)
    {
        ["ENG"] = new() { ["preparing"] = "Preparing deck…" },
        ["KOR"] = new() { ["preparing"] = "덱 준비 중" },
        ["JPN"] = new() { ["preparing"] = "デッキ準備中…" },
        ["ZHS"] = new() { ["preparing"] = "准备牌组…" },
        ["DEU"] = new() { ["preparing"] = "Deck wird vorbereitet…" },
        ["ESP"] = new() { ["preparing"] = "Preparando mazo…" },
        ["SPA"] = new() { ["preparing"] = "Preparando mazo…" },
        ["FRA"] = new() { ["preparing"] = "Préparation du deck…" },
        ["ITA"] = new() { ["preparing"] = "Preparazione del mazzo…" },
        ["POL"] = new() { ["preparing"] = "Przygotowywanie talii…" },
        ["PTB"] = new() { ["preparing"] = "Preparando o baralho…" },
        ["RUS"] = new() { ["preparing"] = "Подготовка колоды…" },
        ["THA"] = new() { ["preparing"] = "กำลังเตรียมสำรับ…" },
        ["TUR"] = new() { ["preparing"] = "Deste hazırlanıyor…" },
    };
}
