// SPDX-License-Identifier: GPL-2.0-only
using System.Text.Json.Nodes;

namespace NekoDrop;

/// <summary>What a module's show_dialog asks for, checked: plain text, one to three buttons, at most one text box.</summary>
public sealed record ModuleDialog(string Title, string Text, IReadOnlyList<string> Buttons, ModuleDialogInput? Input)
{
    public const int MaxTitle = 64, MaxText = 1000, MaxButtons = 3, MaxButton = 24, MaxInput = 200;

    /// <summary>Throws FormatException with the reason the module gets. No buttons: an empty list (the window shows OK).</summary>
    public static ModuleDialog Parse(JsonObject args)
    {
        var title = Line(args["title"], "title", MaxTitle);
        if (title.Length == 0) throw new FormatException("title is missing");
        var buttons = new List<string>();
        if (args["buttons"] is { } given)
        {
            if (given is not JsonArray list || list.Count is < 1 or > MaxButtons)
                throw new FormatException($"buttons: 1 to {MaxButtons} texts");
            foreach (var b in list)
            {
                var label = Line(b, "buttons", MaxButton);
                if (label.Length == 0) throw new FormatException("buttons: a text is empty");
                buttons.Add(label);
            }
        }
        ModuleDialogInput? input = null;
        if (args["input"] is { } box)
        {
            if (box is not JsonObject o) throw new FormatException("input must be an object");
            int max = MaxInput;
            if (o["maxLength"] is { } m && (m is not JsonValue v || !v.TryGetValue(out max) || max is < 1 or > MaxInput))
                throw new FormatException($"input.maxLength: 1 to {MaxInput}");
            input = new ModuleDialogInput(Line(o["label"], "input.label", MaxTitle), Line(o["value"], "input.value", max), max);
        }
        return new ModuleDialog(title, Clean(Str(args["text"], "text"), MaxText, lines: true), buttons, input);
    }

    static string Str(JsonNode? node, string key) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => throw new FormatException($"{key} must be text"),
    };

    static string Line(JsonNode? node, string key, int max) => Clean(Str(node, key), max, lines: false);

    /// <summary>No control or text-direction characters: they could make the text read as something else.</summary>
    static string Clean(string s, int max, bool lines)
    {
        s = s.Replace("\r\n", "\n");
        if (!lines) s = s.Replace('\n', ' ');
        s = string.Concat(s.Where(c => c == '\n' || !char.IsControl(c) &&
            c is not ((>= '‪' and <= '‮') or (>= '⁦' and <= '⁩')))).Trim();
        if (s.Length <= max) return s;
        return s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)];
    }
}

public sealed record ModuleDialogInput(string Label, string Value, int MaxLength);

/// <summary>
/// Keeps a module from flooding the screen: one dialog at a time, one a second,
/// and none for 30 seconds after the user closed one without answering. Outlives
/// the module's process, so restarting does not reset it.
/// </summary>
public sealed class ModuleDialogGate
{
    public const int Interval = 1000, AfterClosed = 30_000;
    bool _open;
    long _next;

    /// <summary>Null when the dialog may open, else the error for the module.</summary>
    public string? Enter(long now)
    {
        lock (this)
        {
            if (_open) return "busy";
            if (now < _next) return "too often";
            _open = true;
            _next = now + Interval;
            return null;
        }
    }

    public void Leave(long now, bool answered)
    {
        lock (this)
        {
            if (!_open) return;
            _open = false;
            if (!answered) _next = now + AfterClosed;
        }
    }
}
