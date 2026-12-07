using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using Modelib.Adapters.SpireNet;
using SpireHost.Driver;
using SpireHost.Obs.Encoding;
using SpireHost.Obs.Schema;
using Sts2Headless;
using ModelibDecision = Sts2Headless.Decision;
using ModelibDecisionKind = Sts2Headless.DecisionKind;

namespace Modelib.Adapters;

/// <summary>
/// Standalone SpireNet observation adapter plugin (<c>id = "spirenet"</c>) using the unmodified SpireHost v0.114.0
/// <c>ObsEncoder</c> (<c>public_inputs_v2</c> + <c>calc3</c> + <c>calc4</c>). Emits exact SpireNet binary frames
/// wrapped in the versioned <c>SNM1</c> envelope together with a deterministic SpireNet-action-to-Modelib-choice
/// mapping table. Strictly read-only under Modelib's encoding write guard; hidden draw-order bit 10 is refused.
/// </summary>
public sealed class SpireNetAdapter : IObservationAdapter
{
    public const string AdapterId = "spirenet";
    public const string AdapterVersion = "1.6.2";

    public string Id => AdapterId;
    public string Version => AdapterVersion;

    public IReadOnlyDictionary<string, object?> Describe()
    {
        var desc = new Dictionary<string, object?>
        {
            ["schema_version"] = SchemaV1.Version,
            ["envelope_format"] = SpireNetEnvelope.MagicString,
            ["envelope_version"] = SpireNetEnvelope.Version,
            ["default_reset_flags"] = SpireNetOptions.DefaultResetFlags,
            ["preset_reset_flags"] = new Dictionary<string, int>
            {
                ["legacy"] = SpireNetOptions.LegacyResetFlags,
                ["structured"] = SpireNetOptions.StructuredResetFlags,
                ["public_inputs_v2"] = SpireNetOptions.DefaultResetFlags,
                ["calc3"] = SpireNetOptions.Calc3ResetFlags,
                ["calc4"] = SpireNetOptions.Calc4ResetFlags,
            },
            ["parameters"] = SpireNetOptions.AllowedParameters,
        };

        string? defaultDir = SpireNetVocabLocator.TryFindDefaultDir();
        if (defaultDir != null)
        {
            try
            {
                SpireNetVocabAssets assets = SpireNetVocabLocator.Load(defaultDir);
                desc["vocab_hash"] = assets.Vocab.Hash;
                desc["vocab_hash_hex"] = $"0x{assets.VocabHashU:X8}";
                desc["catalog_hash"] = assets.CatalogHash;
                desc["catalog_hash_hex"] = $"0x{assets.CatalogHashU:X8}";
                desc["vocab_game_version"] = assets.Vocab.GameVersion;
            }
            catch (Exception ex)
            {
                desc["vocab_problem"] = $"{ex.GetType().Name}: {ex.Message}";
            }
        }
        else
        {
            desc["vocab_problem"] = $"未在默认位置找到 SpireNet 词表（vocab.json / catalog_hash.json；可通过 adapter.vocab_dir 或 {SpireNetVocabLocator.EnvVar} 指定）。";
        }

        return desc;
    }

    public IObservationEncoder Open(JsonElement adapterParams)
    {
        SpireNetOptions opts = SpireNetOptions.Parse(adapterParams);
        SpireNetVocabAssets assets = SpireNetVocabLocator.Load(opts.VocabDir);
        SpireNetInstrumentation.TryEnsureInstalled();
        return new Encoder(opts, assets);
    }

    private sealed class Encoder : IObservationEncoder
    {
        private readonly SpireNetOptions _options;
        private readonly SpireNetVocabAssets _assets;
        private readonly ObsEncoder _encoder;
        private readonly ObsEncoder _classProvider;
        private readonly SpireNetDecisionTranslator _translator = new();
        private readonly EpisodeCounters _counters = new();

        private RunState? _currentRun;
        private RunContext? _currentContext;
        private int _episodeId;
        private int _stepId;
        private bool _attachedMidRunDrawPartial;

        public Encoder(SpireNetOptions options, SpireNetVocabAssets assets)
        {
            _options = options;
            _assets = assets;
            int effectiveFlags = SpireNetInstrumentation.DrawHooksFullyInstalled
                ? options.ResetFlags
                : (options.ResetFlags & ~ResetFlag.KnownDrawPositions);
            _encoder = new ObsEncoder(assets.Vocab, assets.Templates)
            {
                CatalogHash = assets.CatalogHash,
                Options = EncoderOptions.FromResetFlags(effectiveFlags, viewMode: 0, viewSeat: -1),
            };
            _classProvider = new ObsEncoder(assets.Vocab, assets.Templates)
            {
                CatalogHash = assets.CatalogHash,
            };

            Fingerprint = options.BuildFingerprint(AdapterId, AdapterVersion, assets.VocabHashU, assets.CatalogHashU);
            Info = options.BuildInfo(assets.VocabHashU, assets.CatalogHashU, assets.Vocab.GameVersion);
        }

        public string Fingerprint { get; }
        public IReadOnlyDictionary<string, object?> Info { get; }

        public void OnReset()
        {
            // Keep EncodingWriteGuard's privileged-off invariants aligned.
            Observation.Privileged = false;
            Observation.FutureContent = false;
            Observation.Oracle = false;

            // Preserve RunContext/DrawKnowledge if Modelib calls OnReset() between advice frames on the same RunState.
            _translator.ResetTransientState();
            RunState? liveRun = TryGetLiveRunState();
            if (liveRun == null || !ReferenceEquals(liveRun, _currentRun))
            {
                _currentRun = null;
                _currentContext = null;
                _stepId = 0;
            }
        }

        public byte[] Encode(RunSession run, ModelibDecision decision)
        {
            SpireNetInstrumentation.TryEnsureInstalled();
            bool drawHooksOk = SpireNetInstrumentation.DrawHooksFullyInstalled;
            _encoder.Options.KnownDrawPositions = drawHooksOk && _options.KnownDrawPositions;

            RunState? state = TryGetLiveRunState();
            if (decision.Kind is ModelibDecisionKind.GameOver or ModelibDecisionKind.Stuck || state == null)
                return EncodeTerminalEnvelope(state, decision);

            if (state.Players.Count != 1)
                throw new NotSupportedException($"SpireNet 适配器仅支持单人模式（当前玩家数 {state.Players.Count}）。");

            RunContext ctx = EnsureRunContext(state);
            if (!drawHooksOk)
            {
                ctx.DrawKnowledge.Clear();
            }
            SpireNetWinHistory.Fill(state, _counters);

            HashSet<CardModel> liveCards = CollectLiveCards(state, decision);
            using (SpireNetInstrumentation.EnterPreviewCloneGuard(liveCards))
            {
                TranslatedSpireNetDecision translated = _translator.Translate(run, ctx, _classProvider, decision);
                _stepId++;
                _encoder.EncodeDecision(translated.Spire, _episodeId, _stepId, autoSteps: 0);
                ReadOnlySpan<byte> rawFrame = _encoder.Payload;

                SpireNetEnvelopeFlags flags = SpireNetEnvelopeFlags.None;
                if (translated.Mapping.UnmappedSpire.Count > 0) flags |= SpireNetEnvelopeFlags.HasUnmappedSpireActions;
                if (translated.UsedCardSelectFallback) flags |= SpireNetEnvelopeFlags.CardSelectFallback;
                if (_attachedMidRunDrawPartial) flags |= SpireNetEnvelopeFlags.AttachedMidRunDrawPartial;

                var meta = new SpireNetEnvelopeMetadata
                {
                    Version = SpireNetEnvelope.Version,
                    ModelibKind = decision.Kind.ToString(),
                    SpireKind = translated.Spire.Kind.ToString(),
                    SpireSubKind = translated.Spire.SubKind,
                    ResetFlags = _options.ResetFlags,
                    NModelibChoices = decision.Choices.Count,
                    NSpireActions = translated.Spire.Actions.Count,
                    SpireToModelib = translated.Mapping.SpireToModelib,
                    MergedChoiceGroups = translated.Mapping.MergedChoiceGroups,
                    UnmappedSpireActions = translated.Mapping.UnmappedSpire,
                    UnmappedModelibChoices = translated.Mapping.UnmappedModelib,
                    EpisodeId = _episodeId,
                    StepId = _stepId,
                    VocabHash = _assets.Vocab.Hash,
                    CatalogHash = _assets.CatalogHash,
                };

                return SpireNetEnvelope.Pack(rawFrame, meta, flags);
            }
        }

        private byte[] EncodeTerminalEnvelope(RunState? state, ModelibDecision decision)
        {
            _stepId++;
            if (state != null && state.Players.Count == 1)
            {
                RunContext ctx = EnsureRunContext(state);
                if (!SpireNetInstrumentation.DrawHooksFullyInstalled)
                {
                    _encoder.Options.KnownDrawPositions = false;
                    ctx.DrawKnowledge.Clear();
                }
                SpireNetWinHistory.Fill(state, _counters);
                HashSet<CardModel> liveCards = CollectLiveCards(state, decision);
                using (SpireNetInstrumentation.EnterPreviewCloneGuard(liveCards))
                {
                    _encoder.EncodeTerminal(ctx, _episodeId, _stepId, autoSteps: 0);
                }
            }
            else
            {
                _encoder.EncodeBareTerminal(_episodeId, _stepId, autoSteps: 0, nSeats: 1);
            }

            var meta = new SpireNetEnvelopeMetadata
            {
                Version = SpireNetEnvelope.Version,
                ModelibKind = decision.Kind.ToString(),
                SpireKind = SpireHost.Driver.DecisionKind.Terminal.ToString(),
                SpireSubKind = 0,
                ResetFlags = _options.ResetFlags,
                NModelibChoices = decision.Choices.Count,
                NSpireActions = 0,
                SpireToModelib = Array.Empty<int>(),
                UnmappedSpireActions = new List<UnmappedSpireAction>(),
                UnmappedModelibChoices = new List<int>(),
                EpisodeId = _episodeId,
                StepId = _stepId,
                VocabHash = _assets.Vocab.Hash,
                CatalogHash = _assets.CatalogHash,
            };

            return SpireNetEnvelope.Pack(_encoder.Payload, meta, SpireNetEnvelopeFlags.IsTerminal);
        }

        private RunContext EnsureRunContext(RunState state)
        {
            SpireNetInstrumentation.EnsureRunTracked(state);
            if (_currentContext == null || !ReferenceEquals(_currentRun, state))
            {
                _currentRun = state;
                DrawPileKnowledge sharedDk = SpireNetInstrumentation.GetOrCreateDrawKnowledge(state);
                _currentContext = new RunContext(state, _counters, RunManager.Instance, sharedDk);
                _translator.ResetTransientState();
                _episodeId++;
                _stepId = 0;
                _attachedMidRunDrawPartial = CombatManager.Instance.IsInProgress && state.VisitedMapCoords.Count > 0;
            }
            return _currentContext;
        }

        private static RunState? TryGetLiveRunState()
        {
            try { return RunManager.Instance?.DebugOnlyGetState(); }
            catch { return null; }
        }

        private static HashSet<CardModel> CollectLiveCards(RunState state, ModelibDecision? decision)
        {
            var set = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
            if (state.Players.Count > 0)
            {
                Player me = state.Players[0];
                AddPile(set, me.Deck.Cards);
                if (CombatManager.Instance.IsInProgress && me.PlayerCombatState is { } pcs)
                {
                    AddPile(set, pcs.Hand.Cards);
                    AddPile(set, pcs.DrawPile.Cards);
                    AddPile(set, pcs.DiscardPile.Cards);
                    AddPile(set, pcs.ExhaustPile.Cards);
                    AddPile(set, pcs.PlayPile.Cards);
                }
            }
            if (decision != null)
            {
                foreach (var ch in decision.Choices)
                {
                    if (ch.A is CardModel ca) set.Add(ca);
                    if (ch.B is CardModel cb) set.Add(cb);
                }
                foreach (var shown in decision.Shown)
                {
                    if (shown.Obj is CardModel sc) set.Add(sc);
                }
            }
            return set;
        }

        private static void AddPile(HashSet<CardModel> set, IReadOnlyList<CardModel> cards)
        {
            for (int i = 0; i < cards.Count; i++) set.Add(cards[i]);
        }
    }
}
