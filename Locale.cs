using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Windows.Markup;

namespace DualPlay;

internal static class Locale
{
    internal static string Language { get; set; } = "en";
    internal static bool IsRussian => Language == "ru";
    internal static string Text(string english, string russian) => IsRussian ? russian : english;

    private static readonly Lazy<Dictionary<string, string>> English = new(() => Load("en"));
    private static readonly Lazy<Dictionary<string, string>> Russian = new(() => Load("ru"));

    internal static string Label(string key)
    {
        if (IsRussian && Russian.Value.TryGetValue(key, out string? russian)) return russian;
        return English.Value.TryGetValue(key, out string? english) ? english : key;
    }

    private static Dictionary<string, string> Load(string language)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"DualPlay.Localization.{language}.json")
            ?? throw new InvalidOperationException($"Missing UI resources for {language}.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidOperationException($"Invalid UI resources for {language}.");
    }
}

public sealed class LocExtension(string key) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Locale.Label(key);
}
