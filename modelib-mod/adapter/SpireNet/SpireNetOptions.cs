using System.Text.Json;

namespace Modelib.Adapters.SpireNet;

/// <summary>
/// Validated configuration parsed from Modelib hello <c>adapter</c> parameters for the <c>spirenet</c> adapter.
/// Pure (no game types), so <c>Modelib.Tests</c> links and unit-tests it directly without game assemblies.
/// Enforces the fair-play boundary (refuses hidden draw-order bit 10 and unsupported flags).
/// </summary>
public sealed class SpireNetOptions
{
    // Bit definitions mirror SpireHost.Obs.Schema.ResetFlag (vendor/spirenet/host/SpireHost.Obs/Schema/SchemaV1.cs).
    public const int FlagAutoSingle = 1 << 0;
    public const int FlagMapInCombat = 1 << 1;
    public const int FlagDeckInCombat = 1 << 2;
    public const int FlagUpgradePreviews = 1 << 3;
    public const int FlagTargetPreviews = 1 << 4;
    public const int FlagElideUnchanged = 1 << 5;
    public const int FlagAskEverySeat = 1 << 6;
    public const int FlagOfferUndoEndTurn = 1 << 7;
    public const int FlagForecast = 1 << 8;
    public const int FlagCalc = 1 << 9;
    public const int ForbiddenHiddenBit = 1 << 10; // Training-only privileged draw-order trailer; strictly forbidden.
    public const int FlagKnownDrawPositions = 1 << 11;
    public const int FlagStructuredRefs = 1 << 12;
    public const int FlagPublicInputsV2 = 1 << 13;
    public const int FlagCalcTainted = 1 << 14;
    public const int FlagCalcWitheringPresence = 1 << 15;
    public const int FlagCalcSteamEruption = 1 << 16;
    public const int FlagCalcFoolDoubleBlock = 1 << 17;
    public const int FlagCalcFoolStretchOnce = 1 << 18;
    public const int FlagCalcReplayPowers = 1 << 19;
    public const int FlagCalcOnceModifiers = 1 << 20;
    public const int FlagCalcBlockAndLethalGuards = 1 << 21;
    public const int FlagCalcNecroRegentTruth = 1 << 22;
    public const int FlagCalcClassTruthMisc = 1 << 23;
    public const int FlagCalc4Truth = 1 << 24;

    /// <summary>All 10 Calc3 truth-fix bits (bits 14..23 = 16760832).</summary>
    public const int Calc3Mask =
        FlagCalcTainted
        | FlagCalcWitheringPresence
        | FlagCalcSteamEruption
        | FlagCalcFoolDoubleBlock
        | FlagCalcFoolStretchOnce
        | FlagCalcReplayPowers
        | FlagCalcOnceModifiers
        | FlagCalcBlockAndLethalGuards
        | FlagCalcNecroRegentTruth
        | FlagCalcClassTruthMisc; // 16760832

    /// <summary>Legacy v2.0 / Silent v133333 reset flags (795): AUTO_SINGLE | MAP_IN_COMBAT | UPGRADE_PREVIEWS | TARGET_PREVIEWS | FORECAST | CALC.</summary>
    public const int LegacyResetFlags =
        FlagAutoSingle | FlagMapInCombat | FlagUpgradePreviews | FlagTargetPreviews | FlagForecast | FlagCalc; // 795

    /// <summary>Structured-obs reset flags (6939, Defect v31332): Legacy + KNOWN_DRAW_POSITIONS | STRUCTURED_REFS.</summary>
    public const int StructuredResetFlags =
        LegacyResetFlags | FlagKnownDrawPositions | FlagStructuredRefs; // 6939

    /// <summary>Full PublicInputsV2 reset flags (15131, default): Structured + PUBLIC_INPUTS_V2.</summary>
    public const int DefaultResetFlags =
        StructuredResetFlags | FlagPublicInputsV2; // 15131

    /// <summary>PublicInputsV2 + all 10 Calc3 truth-fix bits (16775963; v0.114.0 6-role baseline).</summary>
    public const int Calc3ResetFlags =
        DefaultResetFlags | Calc3Mask; // 16775963

    /// <summary>Calc3 + Calc4 truth &amp; event-relic structured-ref bit (33553179).</summary>
    public const int Calc4ResetFlags =
        Calc3ResetFlags | FlagCalc4Truth; // 33553179

    /// <summary>All public bits accepted in <c>reset_flags</c> (bits 0..4, 8..9, 11..24).</summary>
    public const int AllowedResetFlagMask =
        FlagAutoSingle
        | FlagMapInCombat
        | FlagDeckInCombat
        | FlagUpgradePreviews
        | FlagTargetPreviews
        | FlagForecast
        | FlagCalc
        | FlagKnownDrawPositions
        | FlagStructuredRefs
        | FlagPublicInputsV2
        | Calc3Mask
        | FlagCalc4Truth;

    public static readonly string[] AllowedParameters =
    {
        "reset_flags",
        "known_draw_positions",
        "structured_obs",
        "public_inputs_v2",
        "calc",
        "calc3",
        "calc4",
        "forecast",
        "map_in_combat",
        "deck_in_combat",
        "upgrade_previews",
        "target_previews",
        "vocab_dir",
    };

    public int ResetFlags { get; }
    public string? VocabDir { get; }

    public bool MapInCombat => (ResetFlags & FlagMapInCombat) != 0;
    public bool DeckInCombat => (ResetFlags & FlagDeckInCombat) != 0;
    public bool UpgradePreviews => (ResetFlags & FlagUpgradePreviews) != 0;
    public bool TargetPreviews => (ResetFlags & FlagTargetPreviews) != 0;
    public bool Forecast => (ResetFlags & FlagForecast) != 0;
    public bool Calc => (ResetFlags & FlagCalc) != 0;
    public bool KnownDrawPositions => (ResetFlags & FlagKnownDrawPositions) != 0;
    public bool StructuredObs => (ResetFlags & FlagStructuredRefs) != 0;
    public bool PublicInputsV2 => (ResetFlags & FlagPublicInputsV2) != 0;
    public bool Calc3All => (ResetFlags & Calc3Mask) == Calc3Mask;
    public bool Calc4 => (ResetFlags & FlagCalc4Truth) != 0;

    public SpireNetOptions(int resetFlags, string? vocabDir)
    {
        ValidateResetFlags(resetFlags);
        ResetFlags = resetFlags;
        VocabDir = vocabDir;
    }

    public static SpireNetOptions Parse(JsonElement adapterParams)
    {
        if (adapterParams.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("adapter 参数必须是 JSON 对象。");

        RejectUnknownParams(adapterParams, AllowedParameters);

        int flags = DefaultResetFlags;
        if (adapterParams.TryGetProperty("reset_flags", out JsonElement rfProp) && rfProp.ValueKind != JsonValueKind.Null)
        {
            if (rfProp.ValueKind != JsonValueKind.Number || !rfProp.TryGetInt32(out int parsed))
                throw new ArgumentException("adapter.reset_flags 必须是 32 位整数。");
            ValidateResetFlags(parsed);
            flags = parsed;
        }

        flags = ApplyBoolOverride(adapterParams, "map_in_combat", FlagMapInCombat, flags);
        flags = ApplyBoolOverride(adapterParams, "deck_in_combat", FlagDeckInCombat, flags);
        flags = ApplyBoolOverride(adapterParams, "upgrade_previews", FlagUpgradePreviews, flags);
        flags = ApplyBoolOverride(adapterParams, "target_previews", FlagTargetPreviews, flags);
        flags = ApplyBoolOverride(adapterParams, "forecast", FlagForecast, flags);
        flags = ApplyBoolOverride(adapterParams, "calc", FlagCalc, flags);
        flags = ApplyBoolOverride(adapterParams, "known_draw_positions", FlagKnownDrawPositions, flags);
        flags = ApplyBoolOverride(adapterParams, "structured_obs", FlagStructuredRefs, flags);
        flags = ApplyBoolOverride(adapterParams, "public_inputs_v2", FlagPublicInputsV2, flags);
        flags = ApplyBoolOverride(adapterParams, "calc3", Calc3Mask, flags);
        flags = ApplyBoolOverride(adapterParams, "calc4", FlagCalc4Truth, flags);

        string? vocabDir = null;
        if (adapterParams.TryGetProperty("vocab_dir", out JsonElement vdProp) && vdProp.ValueKind != JsonValueKind.Null)
        {
            if (vdProp.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(vdProp.GetString()))
                throw new ArgumentException("adapter.vocab_dir 必须是非空字符串。");
            vocabDir = vdProp.GetString()!.Trim();
        }

        ValidateResetFlags(flags);
        return new SpireNetOptions(flags, vocabDir);
    }

    private static void RejectUnknownParams(JsonElement obj, IReadOnlyList<string> allowed)
    {
        var set = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, "id", StringComparison.Ordinal))
                continue;
            if (!set.Contains(prop.Name))
                throw new ArgumentException($"adapter 含未知参数 \"{prop.Name}\"（允许：{string.Join("、", allowed)}）。");
        }
    }

    public static void ValidateResetFlags(int flags)
    {
        if (flags < 0)
            throw new ArgumentException($"adapter.reset_flags 不能为负数（收到 {flags}）。");
        if ((flags & ForbiddenHiddenBit) != 0)
            throw new NotSupportedException("adapter.reset_flags 禁止启用 HIDDEN (bit 10 / 1024)：Modelib 适配器仅允许公开信息。");
        if ((flags & FlagElideUnchanged) != 0)
            throw new ArgumentException("adapter.reset_flags 不支持 ELIDE_UNCHANGED (bit 5 / 32)：Modelib 帧必须是独立完整帧。");
        if ((flags & (FlagAskEverySeat | FlagOfferUndoEndTurn)) != 0)
            throw new ArgumentException("adapter.reset_flags 不支持多人协作标志位（bit 6/7）：SpireNet Modelib 适配器仅支持单人模式。");
        int unknown = flags & ~AllowedResetFlagMask;
        if (unknown != 0)
            throw new ArgumentException($"adapter.reset_flags 含未知或不支持的标志位：0x{unchecked((uint)unknown):X}（完整值 {flags}）。");
        if ((flags & FlagCalc) != 0 && (flags & FlagTargetPreviews) == 0)
            throw new ArgumentException("adapter.calc (bit 9) 需要同时开启 target_previews (bit 4)。");
    }

    public string BuildFingerprint(string adapterId, string version, uint vocabHash, uint catalogHash) =>
        $"{adapterId}@{version}:flags={ResetFlags}:vh={vocabHash:x8}:ch={catalogHash:x8}";

    public IReadOnlyDictionary<string, object?> BuildInfo(uint vocabHash, uint catalogHash, string vocabGameVersion) =>
        new Dictionary<string, object?>
        {
            ["envelope_format"] = SpireNetEnvelope.MagicString,
            ["envelope_version"] = SpireNetEnvelope.Version,
            ["reset_flags"] = ResetFlags,
            ["map_in_combat"] = MapInCombat,
            ["deck_in_combat"] = DeckInCombat,
            ["upgrade_previews"] = UpgradePreviews,
            ["target_previews"] = TargetPreviews,
            ["forecast"] = Forecast,
            ["calc"] = Calc,
            ["known_draw_positions"] = KnownDrawPositions,
            ["structured_obs"] = StructuredObs,
            ["public_inputs_v2"] = PublicInputsV2,
            ["calc3"] = Calc3All,
            ["calc4"] = Calc4,
            ["vocab_hash"] = unchecked((int)vocabHash),
            ["vocab_hash_hex"] = $"0x{vocabHash:X8}",
            ["catalog_hash"] = unchecked((int)catalogHash),
            ["catalog_hash_hex"] = $"0x{catalogHash:X8}",
            ["vocab_game_version"] = vocabGameVersion,
        };

    private static int ApplyBoolOverride(JsonElement obj, string name, int mask, int flags)
    {
        if (!obj.TryGetProperty(name, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
            return flags;
        if (prop.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ArgumentException($"adapter.{name} 必须是布尔值。");
        return prop.GetBoolean() ? (flags | mask) : (flags & ~mask);
    }
}
