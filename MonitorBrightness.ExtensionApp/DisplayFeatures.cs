using System.Globalization;

namespace MonitorBrightness.ExtensionApp;

internal enum DisplayControlKind
{
    Slider,
    Toggle,
    Choice,
}

internal sealed record DisplayFeatureOption(uint Value, string Label);

internal sealed class DisplayFeatureDefinition
{
    public required string Key { get; init; }
    public byte? VcpCode { get; init; }
    public required string Label { get; init; }
    public required string Glyph { get; init; }
    public required DisplayControlKind Kind { get; init; }
    public bool DefaultEnabled { get; init; }
    public int Order { get; init; }
    public IReadOnlyDictionary<uint, string>? ValueLabels { get; init; }
    public uint ToggleOnValue { get; init; } = 1;
    public uint ToggleOffValue { get; init; } = 0;

    public string FormatValueLabel(uint value) =>
        ValueLabels is not null && ValueLabels.TryGetValue(value, out var label)
            ? label
            : $"0x{value:X2}";
}

internal sealed class DisplayFeatureState
{
    public required DisplayFeatureDefinition Definition { get; init; }
    public uint CurrentValue { get; set; }
    public uint MinValue { get; set; }
    public uint MaxValue { get; set; } = 100;
    public bool HasValue { get; set; }
    public IReadOnlyList<DisplayFeatureOption> Options { get; init; } = [];

    public bool IsPercentScale => MinValue == 0 && MaxValue == 100;

    public byte ToPercent()
    {
        if (MaxValue <= MinValue) return 0;
        return (byte)Math.Clamp((int)Math.Round((CurrentValue - MinValue) * 100.0 / (MaxValue - MinValue)), 0, 100);
    }

    public uint FromPercent(byte percent)
    {
        if (MaxValue <= MinValue) return MinValue;
        return (uint)Math.Clamp(Math.Round(MinValue + (MaxValue - MinValue) * percent / 100.0), MinValue, MaxValue);
    }

    public string FormatDisplayValue() =>
        Definition.Kind switch
        {
            DisplayControlKind.Slider when !HasValue => "—",
            DisplayControlKind.Slider when IsPercentScale => $"{CurrentValue}%",
            DisplayControlKind.Slider => $"{CurrentValue}/{MaxValue}",
            DisplayControlKind.Toggle when !HasValue => "—",
            DisplayControlKind.Toggle => CurrentValue == Definition.ToggleOnValue ? "On" : "Off",
            DisplayControlKind.Choice when !HasValue => "—",
            DisplayControlKind.Choice => Definition.FormatValueLabel(CurrentValue),
            _ => $"{CurrentValue}",
        };
}

internal static class DisplayFeatureCatalog
{
    public const string BrightnessKey = "brightness";
    public const string ContrastKey = "contrast";
    public const string VolumeKey = "volume";

    public static readonly DisplayFeatureDefinition Brightness = new()
    {
        Key = BrightnessKey,
        VcpCode = 0x10,
        Label = "Brightness",
        Glyph = "\uE706",
        Kind = DisplayControlKind.Slider,
        DefaultEnabled = true,
        Order = 0,
    };

    public static readonly DisplayFeatureDefinition Contrast = new()
    {
        Key = ContrastKey,
        VcpCode = 0x12,
        Label = "Contrast",
        Glyph = "\uE793",
        Kind = DisplayControlKind.Slider,
        Order = 10,
    };

    public static readonly DisplayFeatureDefinition Volume = new()
    {
        Key = VolumeKey,
        VcpCode = 0x62,
        Label = "Volume",
        Glyph = "\uE767",
        Kind = DisplayControlKind.Slider,
        Order = 20,
    };

    public static readonly DisplayFeatureDefinition ColorPreset = new()
    {
        Key = "color_preset",
        VcpCode = 0x14,
        Label = "Color preset",
        Glyph = "\uE790",
        Kind = DisplayControlKind.Choice,
        Order = 40,
        ValueLabels = new Dictionary<uint, string>
        {
            [0x01] = "sRGB",
            [0x02] = "Display Native",
            [0x03] = "4000K",
            [0x04] = "5000K",
            [0x05] = "6500K",
            [0x06] = "7500K",
            [0x07] = "8200K",
            [0x08] = "9300K",
            [0x09] = "10000K",
            [0x0A] = "11500K",
            [0x0B] = "User 1",
            [0x0C] = "User 2",
            [0x0D] = "User 3",
        },
    };

    public static readonly DisplayFeatureDefinition DisplayMode = new()
    {
        Key = "display_mode",
        VcpCode = 0xDC,
        Label = "Display mode",
        Glyph = "\uE771",
        Kind = DisplayControlKind.Choice,
        Order = 45,
        ValueLabels = new Dictionary<uint, string>
        {
            [0x00] = "Standard",
            [0x01] = "Productivity",
            [0x02] = "Mixed",
            [0x03] = "Movie",
            [0x04] = "User defined",
            [0x05] = "Games",
            [0x06] = "Sports",
            [0x07] = "Professional",
            [0x08] = "Standard (Low power)",
        },
    };

    public static readonly DisplayFeatureDefinition Sharpness = new()
    {
        Key = "sharpness",
        VcpCode = 0x87,
        Label = "Sharpness",
        Glyph = "\uE7AD",
        Kind = DisplayControlKind.Slider,
        Order = 50,
    };

    public static readonly DisplayFeatureDefinition Saturation = new()
    {
        Key = "saturation",
        VcpCode = 0x8A,
        Label = "Color saturation",
        Glyph = "\uE790",
        Kind = DisplayControlKind.Slider,
        Order = 55,
    };

    public static readonly DisplayFeatureDefinition RedGain = new()
    {
        Key = "red_gain",
        VcpCode = 0x16,
        Label = "Red gain",
        Glyph = "\uE790",
        Kind = DisplayControlKind.Slider,
        Order = 60,
    };

    public static readonly DisplayFeatureDefinition GreenGain = new()
    {
        Key = "green_gain",
        VcpCode = 0x18,
        Label = "Green gain",
        Glyph = "\uE790",
        Kind = DisplayControlKind.Slider,
        Order = 61,
    };

    public static readonly DisplayFeatureDefinition BlueGain = new()
    {
        Key = "blue_gain",
        VcpCode = 0x1A,
        Label = "Blue gain",
        Glyph = "\uE790",
        Kind = DisplayControlKind.Slider,
        Order = 62,
    };

    public static readonly DisplayFeatureDefinition RedBlackLevel = new()
    {
        Key = "red_black_level",
        VcpCode = 0x6C,
        Label = "Red black level",
        Glyph = "\uE793",
        Kind = DisplayControlKind.Slider,
        Order = 70,
    };

    public static readonly DisplayFeatureDefinition GreenBlackLevel = new()
    {
        Key = "green_black_level",
        VcpCode = 0x6E,
        Label = "Green black level",
        Glyph = "\uE793",
        Kind = DisplayControlKind.Slider,
        Order = 71,
    };

    public static readonly DisplayFeatureDefinition BlueBlackLevel = new()
    {
        Key = "blue_black_level",
        VcpCode = 0x70,
        Label = "Blue black level",
        Glyph = "\uE793",
        Kind = DisplayControlKind.Slider,
        Order = 72,
    };

    public static readonly DisplayFeatureDefinition InputSource = new()
    {
        Key = "input_source",
        VcpCode = 0x60,
        Label = "Input source",
        Glyph = "\uE7F4",
        Kind = DisplayControlKind.Choice,
        Order = 80,
        ValueLabels = new Dictionary<uint, string>
        {
            [0x01] = "VGA 1",
            [0x02] = "VGA 2",
            [0x03] = "DVI 1",
            [0x04] = "DVI 2",
            [0x05] = "Composite 1",
            [0x06] = "Composite 2",
            [0x07] = "S-Video 1",
            [0x08] = "S-Video 2",
            [0x09] = "Tuner 1",
            [0x0A] = "Tuner 2",
            [0x0B] = "Tuner 3",
            [0x0C] = "Component 1",
            [0x0D] = "Component 2",
            [0x0E] = "Component 3",
            [0x0F] = "DisplayPort 1",
            [0x10] = "DisplayPort 2",
            [0x11] = "HDMI 1",
            [0x12] = "HDMI 2",
            [0x13] = "HDMI 3",
            [0x1B] = "USB-C",
        },
    };

    public static readonly DisplayFeatureDefinition PowerMode = new()
    {
        Key = "power_mode",
        VcpCode = 0xD6,
        Label = "Power mode",
        Glyph = "\uE7E8",
        Kind = DisplayControlKind.Choice,
        Order = 90,
        ValueLabels = new Dictionary<uint, string>
        {
            [0x01] = "On",
            [0x02] = "Standby",
            [0x03] = "Suspend",
            [0x04] = "Off (soft)",
            [0x05] = "Off (hard)",
        },
    };

    public static readonly IReadOnlyList<DisplayFeatureDefinition> AllDdcFeatures =
    [
        Brightness,
        Contrast,
        Volume,
        ColorPreset,
        DisplayMode,
        Sharpness,
        Saturation,
        RedGain,
        GreenGain,
        BlueGain,
        RedBlackLevel,
        GreenBlackLevel,
        BlueBlackLevel,
        InputSource,
        PowerMode,
    ];

    public static readonly IReadOnlyDictionary<string, DisplayFeatureDefinition> ByKey =
        AllDdcFeatures.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<DisplayFeatureOption> BuildOptions(
        DisplayFeatureDefinition definition,
        IReadOnlyList<uint>? advertisedValues)
    {
        if (definition.Kind != DisplayControlKind.Choice || advertisedValues is null || advertisedValues.Count == 0)
            return [];

        return advertisedValues
            .Distinct()
            .OrderBy(v => v)
            .Select(v => new DisplayFeatureOption(v, definition.FormatValueLabel(v)))
            .ToArray();
    }
}

internal static class DdcCapabilitiesParser
{
    public static Dictionary<byte, IReadOnlyList<uint>> ParseVcpFeatures(string? capabilities)
    {
        var result = new Dictionary<byte, IReadOnlyList<uint>>();
        if (string.IsNullOrWhiteSpace(capabilities))
            return result;

        var vcpContent = ExtractSection(capabilities, "vcp");
        if (string.IsNullOrWhiteSpace(vcpContent))
            return result;

        var i = 0;
        while (i < vcpContent.Length)
        {
            while (i < vcpContent.Length && char.IsWhiteSpace(vcpContent[i]))
                i++;
            if (i >= vcpContent.Length) break;

            var tokenStart = i;
            while (i < vcpContent.Length && !char.IsWhiteSpace(vcpContent[i]) && vcpContent[i] != '(' && vcpContent[i] != ')')
                i++;

            var codeToken = vcpContent[tokenStart..i];
            var hasCode = byte.TryParse(codeToken, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code);

            while (i < vcpContent.Length && char.IsWhiteSpace(vcpContent[i]))
                i++;

            var values = new List<uint>();
            if (i < vcpContent.Length && vcpContent[i] == '(')
            {
                var closeIdx = FindMatchingParen(vcpContent, i);
                var inner = closeIdx > i ? vcpContent[(i + 1)..closeIdx] : vcpContent[(i + 1)..];
                foreach (var part in inner.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (uint.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var val))
                        values.Add(val);
                }
                i = closeIdx >= 0 ? closeIdx + 1 : vcpContent.Length;
            }
            else if (i < vcpContent.Length && vcpContent[i] == ')')
            {
                i++;
            }

            if (hasCode)
                result[code] = values;
        }

        return result;
    }

    private static string? ExtractSection(string input, string sectionName)
    {
        var searchStart = 0;
        while (searchStart < input.Length)
        {
            var idx = input.IndexOf(sectionName, searchStart, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;

            var validStart = idx == 0 || input[idx - 1] is '(' or ')' or ' ' or '\t' or '\r' or '\n';
            var after = idx + sectionName.Length;
            if (validStart && after < input.Length && input[after] == '(')
            {
                var closeIdx = FindMatchingParen(input, after);
                return closeIdx > after ? input[(after + 1)..closeIdx] : input[(after + 1)..];
            }
            searchStart = idx + sectionName.Length;
        }
        return null;
    }

    private static int FindMatchingParen(string text, int openIndex)
    {
        var depth = 0;
        for (var i = openIndex; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }
}
