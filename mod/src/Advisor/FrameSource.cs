using System;
using System.Collections.Generic;
using System.IO;
using MegaCrit.Sts2.Core.Models;
using SpireAdvisor.Game;
using SpireHost.Driver;
using SpireHost.Obs.Encoding;
using SpireHost.Obs.Schema;
using SpireHost.Obs.Vocab;

namespace SpireAdvisor.Advisor;

/// <summary>
/// The host's observation encoder (HostSrc) with the vocabulary the checkpoint was trained on and the RESET flags of
/// training (795 = AUTO_SINGLE | MAP_IN_COMBAT | UPGRADE_PREVIEWS | TARGET_PREVIEWS | FORECAST | CALC, TEAM view).
/// Compatible with BaseLib and other content/localization mods: extra modded models, DynamicVars, and localization keys
/// are logged as diagnostics and safely mapped to &lt;UNK&gt; at runtime instead of aborting startup.
/// </summary>
public sealed class FrameSource
{
    public const int ResetFlags = 795;

    public readonly VocabSet Vocab;
    public readonly int CatalogHash;
    public readonly ObsEncoder Encoder;
    public int CurrentResetFlags { get; private set; } = ResetFlags;
    public int EffectiveResetFlags { get; private set; } = ResetFlags;

    /// <summary>Non-empty if the running game version differs from the vocabulary's trained game version.</summary>
    public readonly string VersionWarning = "";

    /// <summary>Number of non-vanilla models detected in ModelDb.All (from BaseLib / other content mods).</summary>
    public readonly int ModdedModelCount;

    /// <summary>The canonical card-class provider (host ObsModule.ClassEncoder: default options).</summary>
    public readonly ObsEncoder ClassProvider;

    public FrameSource(string vocabDir, string gameVersion)
    {
        string vp = Path.Combine(vocabDir, "vocab.json");
        string cp = Path.Combine(vocabDir, "catalog.json");
        Vocab = VocabSet.FromJson(CanonicalJson.ParseFile(vp));
        object? catalog = CanonicalJson.ParseFile(cp);
        CatalogHash = CanonicalJson.Hash(catalog);
        if (!string.IsNullOrEmpty(gameVersion) && !string.Equals(Vocab.GameVersion, gameVersion, StringComparison.OrdinalIgnoreCase))
        {
            VersionWarning = $"vocab {Vocab.GameVersion} != game {gameVersion}";
            Log.Warn($"vocabulary {vp} is for game {Vocab.GameVersion}, running game is {gameVersion}; continuing in compatibility mode (unknown entries will encode as <UNK>)");
        }
        if (catalog is not JObj root || !root.TryGetValue("vocab_hash", out object? vh) || vh == null || unchecked((int)Convert.ToInt64(vh)) != Vocab.Hash)
        {
            throw new InvalidOperationException($"catalog {cp} does not belong to vocabulary 0x{unchecked((uint)Vocab.Hash):X8}");
        }
        ModdedModelCount = InspectModdedModels();
        Templates tpl = new Templates();
        EffectiveResetFlags = SanitizeResetFlags(ResetFlags);
        Encoder = new ObsEncoder(Vocab, tpl) { CatalogHash = CatalogHash, Options = EncoderOptions.FromResetFlags(EffectiveResetFlags, 0, -1) };
        ClassProvider = new ObsEncoder(Vocab, tpl) { CatalogHash = CatalogHash };
    }

    /// <summary>
    /// Lightweight, non-fatal scan of ModelDb.All for models added by other mods (never invokes DynamicVars or IL scans,
    /// and never throws). Unknown models/keys safely map to VocabSet.UnkId (1) during frame encoding.
    /// </summary>
    private int InspectModdedModels()
    {
        try
        {
            Dictionary<string, string> gameToVocab = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach ((string vocabCat, string gameCat) in VocabExport.ModelCategories)
            {
                gameToVocab[gameCat] = vocabCat;
            }
            int extraCount = 0;
            List<string> samples = new List<string>(8);
            foreach (AbstractModel m in ModelDb.All)
            {
                ModelId? id = m?.Id;
                if (id == null)
                {
                    continue;
                }
                if (!gameToVocab.TryGetValue(id.Category, out string? vocabCat) || !Vocab.Has(vocabCat))
                {
                    continue;
                }
                if (VocabExport.IsMock(m!))
                {
                    continue;
                }
                if (!Vocab[vocabCat].Index.ContainsKey(id.Entry))
                {
                    extraCount++;
                    if (samples.Count < 8)
                    {
                        samples.Add(vocabCat + ":" + id.Entry);
                    }
                }
            }
            if (extraCount > 0)
            {
                Log.Info($"detected {extraCount} modded model(s) outside base vocabulary (e.g. {string.Join(", ", samples)}); they will safely encode as <UNK>");
            }
            return extraCount;
        }
        catch (Exception e)
        {
            Log.Warn("modded model scan skipped: " + e.Message);
            return 0;
        }
    }

    public uint VocabHash => unchecked((uint)Vocab.Hash);

    /// <summary>
    /// Updates the encoder's RESET flags dynamically to match the active server model (e.g. 795 legacy, 6939
    /// with KnownDrawPositions + StructuredRefs Table 20, 8987 / 15131 with PublicInputsV2 Tables 21-26,
    /// 16775963 with Calc3 truth fixes, 33553179 with Calc4 truth + event STRUCT_REF fixes,
    /// 67107611 with Calc5 Tables 27-29 + ActDominion, or 134216475 with Calc6/Calc6r4 Tables 30-31 + Orb/Boss truth).
    /// Returns true if the flags changed.
    /// </summary>
    private static int SanitizeResetFlags(int flags)
    {
        // Fail closed: never emit KnownDrawPositions (bit 11) unless all 14 draw-pile hooks installed cleanly.
        if (!DrawKnowledgeTracker.IsFullyInstalled)
        {
            flags &= ~ResetFlag.KnownDrawPositions;
        }
        return flags;
    }

    public bool SetResetFlags(int flags)
    {
        if (flags <= 0 || flags == CurrentResetFlags)
        {
            return false;
        }
        CurrentResetFlags = flags;
        int effective = SanitizeResetFlags(flags);
        if (effective != flags)
        {
            Log.Warn($"DrawKnowledgeTracker not fully installed; masking off KnownDrawPositions (bit 11): requested={flags}, effective={effective}");
        }
        EffectiveResetFlags = effective;
        Encoder.Options = EncoderOptions.FromResetFlags(effective, 0, -1);
        return true;
    }

    /// <summary>Encodes an OBS frame; the bytes are copied (the encoder reuses its buffer).</summary>
    public byte[] Encode(Decision d, int episodeId, int stepId, int autoSteps)
    {
        if (!DrawKnowledgeTracker.IsFullyInstalled)
        {
            Encoder.Options.KnownDrawPositions = false;
            d.Episode?.DrawKnowledge.Clear();
        }
        Encoder.EncodeDecision(d, episodeId, stepId, autoSteps);
        return Encoder.Payload.ToArray();
    }

    /// <summary>A content hash of a frame without the words that change between identical states (episode, step, auto steps, host time).</summary>
    public static ulong ContentHash(byte[] frame)
    {
        ulong h = 14695981039346656037UL;
        for (int i = 0; i < frame.Length; i++)
        {
            int word = i >> 2;
            if (word == Hd.EpisodeId || word == Hd.StepId || word == Hd.AutoSteps || word == Hd.HostUs)
            {
                continue;
            }
            h ^= frame[i];
            h *= 1099511628211UL;
        }
        return h;
    }
}
