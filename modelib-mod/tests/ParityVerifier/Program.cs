using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using Modelib.Adapters;
using SpireHost;
using SpireHost.Boot;
using SpireHost.Driver;
using SpireHost.Obs;
using SpireHost.Obs.Encoding;
using SpireHost.Obs.Schema;
using Sts2Headless;
using ModelibActionKind = Sts2Headless.ActionKind;
using ModelibDecision = Sts2Headless.Decision;
using ModelibDecisionKind = Sts2Headless.DecisionKind;
using SpireDecision = SpireHost.Driver.Decision;
using SpireDecisionKind = SpireHost.Driver.DecisionKind;

[assembly: IgnoresAccessChecksTo("sts2")]
[assembly: IgnoresAccessChecksTo("Modelib")]

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute : Attribute
    {
        public IgnoresAccessChecksToAttribute(string assemblyName) => AssemblyName = assemblyName;
        public string AssemblyName { get; }
    }
}

internal sealed class CallbackObserver : IEpisodeObserver
{
    public Action<RunContext, SpireDecision, int, bool>? OnDec;
    public void OnEpisodeStart(RunContext ctx) { }
    public void OnDecision(RunContext ctx, SpireDecision decision, int chosen, bool auto) => OnDec?.Invoke(ctx, decision, chosen, auto);
    public void OnTerminalState(RunContext ctx, EpisodeResult provisional) { }
    public void OnEpisodeEnd(EpisodeResult result) { }
}

/// <summary>
/// Real-engine verification harness for Modelib.SpireNet:
///   [1/4] Real Modelib AdapterPluginLoader (LoadFromStream) + competition SHA-256 + HIDDEN refusal + untrusted vocab_dir refusal.
///   [2/4] Zero-state-edit CreateFallbackCardReward regression (0 Player.RelicObtained subscriptions added).
///   [3/4] Shared DrawPileKnowledge fairness regression (Advisor A -> MoveToTop -> Play B attach -> shuffle with card still at idx 0 -> B release -> A re-encode -> 0 known draw pos).
///   [4/4] Byte-for-byte SPOB frame parity vs native SpireHost across all 6 characters x 4 reset_flags (795, 6939, 16775963, 33553179) + 1-to-1 action mapping.
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: ParityVerifier <gameDir> <vocabDir> <distModelibSpireNetDir>");
            return 2;
        }
        string gameDir = args[0];
        string vocabDir = args[1];
        string distModDir = args[2];
        GameAssemblies.Install(gameDir);
        return RunAll(gameDir, vocabDir, distModDir);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunAll(string gameDir, string vocabDir, string distModDir)
    {
        // Authorize vocabDir via host-process env var (matching trusted-root enforcement in SpireNetVocabLocator).
        Environment.SetEnvironmentVariable("MODELIB_SPIRENET_VOCAB_DIR", vocabDir);

        Console.WriteLine("=== [1/4] Real AdapterPluginLoader cross-Mod load + competition SHA-256 + HIDDEN & untrusted vocab_dir refusal ===");
        IObservationAdapter adapter = VerifyPluginLoading(distModDir, vocabDir);
        Console.WriteLine($"  PASS: loaded {adapter.Id} v{adapter.Version}");

        var parsedArgs = Args.Parse(new[] { "--selftest-driver", "--game-dir", gameDir, "--vocab-dir", vocabDir });
        int exitCode = HostSession.Run(ProductionHost.Options(null, parsedArgs), session =>
        {
            ObsRuntime.Loaded loaded = ObsRuntime.Load(vocabDir);
            VerifyFallbackCardRewardNoStateMutation(session, adapter);
            VerifyP01SharedDrawKnowledge(session, adapter, vocabDir);
            VerifyP12ByteForByteParity(session, loaded, adapter, vocabDir);
            return 0;
        });

        Console.WriteLine(exitCode == 0 ? "\nALL 4 REAL-ENGINE VERIFICATION SUITES PASSED!" : $"\nFAILED (exit {exitCode})");
        return exitCode;
    }

    private static IObservationAdapter VerifyPluginLoading(string distModDir, string vocabDir)
    {
        string dllPath = Path.Combine(distModDir, "adapter", "SpireNetAdapter.dll");
        string realSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(dllPath))).ToLowerInvariant();
        var mods = new[] { new AdapterPluginLoader.ModDir("Modelib.SpireNet", distModDir) };

        // 1a. Competition mode with wrong SHA must block
        var blockedProblems = new List<string>();
        var blockedAdapters = new Dictionary<string, IObservationAdapter>();
        AdapterPluginLoader.LoadAll<IObservationAdapter>(
            localPluginDir: null,
            loadedMods: mods,
            selfModDir: null,
            context: AssemblyLoadContext.Default,
            competition: true,
            allowedSha256: new HashSet<string>(StringComparer.Ordinal) { new string('0', 64) },
            tryAddAdapter: (a, _, _) => blockedAdapters.TryAdd(a.Id, a),
            problems: blockedProblems);
        if (blockedAdapters.Count != 0 || blockedProblems.Count != 1 || !blockedProblems[0].Contains(realSha))
            throw new Exception($"Competition block check failed: count={blockedAdapters.Count}, problems={string.Join(" | ", blockedProblems)}");

        // 1b. Competition mode with exact SHA loads cleanly via LoadFromStream
        var okProblems = new List<string>();
        var okAdapters = new Dictionary<string, (IObservationAdapter Adapter, string Source, string Sha)>();
        AdapterPluginLoader.LoadAll<IObservationAdapter>(
            localPluginDir: null,
            loadedMods: mods,
            selfModDir: null,
            context: AssemblyLoadContext.Default,
            competition: true,
            allowedSha256: new HashSet<string>(StringComparer.Ordinal) { realSha },
            tryAddAdapter: (a, src, sha) => okAdapters.TryAdd(a.Id, (a, src, sha)),
            problems: okProblems);
        if (okProblems.Count != 0 || !okAdapters.TryGetValue("spirenet", out var hit))
            throw new Exception($"Competition allow check failed: problems={string.Join(" | ", okProblems)}");
        if (hit.Source != "mod:Modelib.SpireNet/adapter/SpireNetAdapter.dll")
            throw new Exception($"Unexpected source label: {hit.Source}");
        if (hit.Adapter.Version != "1.6.2")
            throw new Exception($"Unexpected adapter version: {hit.Adapter.Version}");

        // 1c. HIDDEN bit 10 (1024) must be refused
        using (var hiddenDoc = JsonDocument.Parse($"{{\"reset_flags\": 1024, \"vocab_dir\": {JsonSerializer.Serialize(vocabDir)}}}"))
        {
            bool refused = false;
            try { hit.Adapter.Open(hiddenDoc.RootElement); }
            catch (NotSupportedException) { refused = true; }
            if (!refused) throw new Exception("HIDDEN bit 10 was NOT refused!");
        }

        // 1d. Untrusted outside vocab_dir must be refused
        string outsideDir = Path.Combine(Path.GetTempPath(), "untrusted_spirenet_vocab_probe");
        using (var untrustedDoc = JsonDocument.Parse($"{{\"reset_flags\": 15131, \"vocab_dir\": {JsonSerializer.Serialize(outsideDir)}}}"))
        {
            bool refused = false;
            try { hit.Adapter.Open(untrustedDoc.RootElement); }
            catch (NotSupportedException) { refused = true; }
            if (!refused) throw new Exception("Untrusted outside vocab_dir was NOT refused!");
        }

        Console.WriteLine($"  Competition block/allow OK (sha256={realSha[..16]}...), source={hit.Source}, HIDDEN & untrusted vocab_dir refused.");
        return hit.Adapter;
    }

    private static void VerifyFallbackCardRewardNoStateMutation(HostSession session, IObservationAdapter adapter)
    {
        Console.WriteLine("=== [2/4] Real-Engine Zero-State-Edit CreateFallbackCardReward Regression ===");
        Assembly adapterAsm = adapter.GetType().Assembly;
        Type transType = adapterAsm.GetType("Modelib.Adapters.SpireNet.SpireNetDecisionTranslator")
            ?? throw new Exception("SpireNetDecisionTranslator type not found");
        MethodInfo createFallback = transType.GetMethod("CreateFallbackCardReward", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new Exception("CreateFallbackCardReward method not found");

        FieldInfo? relicObtainedField = typeof(Player).GetField("RelicObtained", BindingFlags.Instance | BindingFlags.NonPublic);
        bool verified = false;
        Exception? capturedEx = null;

        var observer = new CallbackObserver
        {
            OnDec = (ctx, d, _, _) =>
            {
                if (verified || capturedEx != null) return;
                try
                {
                    Player player = ctx.Run.Players[0];
                    int beforeCount = (relicObtainedField?.GetValue(player) as Delegate)?.GetInvocationList().Length ?? 0;

                    var emptyAlts = Array.Empty<CardRewardAlternative>();
                    var dummy1 = (CardReward)createFallback.Invoke(null, new object[] { emptyAlts })!;
                    var dummy2 = (CardReward)createFallback.Invoke(null, new object[] { emptyAlts })!;

                    int afterCount = (relicObtainedField?.GetValue(player) as Delegate)?.GetInvocationList().Length ?? 0;
                    if (afterCount != beforeCount)
                        throw new Exception($"STATE MUTATION LEAK! Player.RelicObtained handlers grew from {beforeCount} to {afterCount}");
                    if (dummy1.CanSkip || dummy1.CanReroll || dummy2.CanSkip || dummy2.CanReroll)
                        throw new Exception($"Unexpected flags on empty-alt fallback CardReward: CanSkip={dummy1.CanSkip}, CanReroll={dummy1.CanReroll}");

                    Console.WriteLine($"  PASS: Player.RelicObtained handler count unchanged ({beforeCount} -> {afterCount}), CanSkip/CanReroll detached OK.");
                    verified = true;
                }
                catch (Exception ex)
                {
                    capturedEx = ex;
                }
            },
        };

        session.RunEpisode(new EpisodeSpec
        {
            Seed = "P11NOEDIT01",
            Characters = new[] { "IRONCLAD" },
            Ascension = 10,
            Scenario = new Scenario { Name = "p11-no-state-edit", StopWhen = _ => verified || capturedEx != null },
        }, new RandomLegalPolicy(777), new EpisodeOptions { MaxPolicyDecisions = 5 }, observer);

        if (capturedEx != null) throw new Exception("Fallback CardReward no-state-edit test failed", capturedEx);
        if (!verified) throw new Exception("Fallback CardReward no-state-edit test never ran!");
    }

    private static void VerifyP01SharedDrawKnowledge(HostSession session, IObservationAdapter adapter, string vocabDir)
    {
        Console.WriteLine("=== [3/4] Real-Engine Shared DrawPileKnowledge Fairness Regression (Attach -> Shuffle -> Release -> Re-Encode) ===");
        using var cfgDoc = JsonDocument.Parse($"{{\"reset_flags\": 16775963, \"vocab_dir\": {JsonSerializer.Serialize(vocabDir)}}}");
        IObservationEncoder encA = adapter.Open(cfgDoc.RootElement);
        IObservationEncoder encB = adapter.Open(cfgDoc.RootElement);

        Assembly adapterAsm = adapter.GetType().Assembly;
        Type instrType = adapterAsm.GetType("Modelib.Adapters.SpireNet.SpireNetInstrumentation")
            ?? throw new Exception("SpireNetInstrumentation type not found");
        MethodInfo moveToTop = instrType.GetMethod("MoveToTopPostfix", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new Exception("MoveToTopPostfix not found");
        MethodInfo randomizeOrder = instrType.GetMethod("RandomizeOrderPostfix", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new Exception("RandomizeOrderPostfix not found");

        bool checkedP01 = false;
        Exception? capturedEx = null;
        var observer = new CallbackObserver
        {
            OnDec = (ctx, d, _, _) =>
            {
                if (checkedP01 || capturedEx != null || d.Kind != SpireDecisionKind.Combat) return;
                try
                {
                    Player player = ctx.Run.Players[0];
                    CardPile drawPile = player.PlayerCombatState!.DrawPile;
                    if (drawPile.Cards.Count < 2) return;

                    ModelibDecision md = BuildModelibDecision(d, player);
                    RunSession dummySession = (RunSession)RuntimeHelpers.GetUninitializedObject(typeof(RunSession));

                    _ = encA.Encode(dummySession, md);

                    CardModel topCard = drawPile.Cards[0];
                    moveToTop.Invoke(null, new object[] { drawPile, topCard });

                    byte[] envA1 = encA.Encode(dummySession, md);
                    int knownBefore = CountKnownDrawPosInSpob(UnwrapSnm1(envA1));
                    if (knownBefore < 1)
                        throw new Exception($"Expected Advisor A to know topCard before shuffle, got knownDrawPos={knownBefore}");

                    byte[] envB1 = encB.Encode(dummySession, md);
                    int knownB = CountKnownDrawPosInSpob(UnwrapSnm1(envB1));
                    if (knownB < 1)
                        throw new Exception($"Expected Play Client B to share known topCard before shuffle, got {knownB}");

                    // Worst-case coincidence: shuffle fires while topCard physically stays at drawPile.Cards[0]
                    randomizeOrder.Invoke(null, new object[] { drawPile, player });
                    if (!ReferenceEquals(drawPile.Cards[0], topCard))
                        throw new Exception("Test invariant broken: topCard should still sit at index 0 for worst-case coincidence");

                    encB.OnReset();
                    byte[] envA2 = encA.Encode(dummySession, md);
                    int knownAfter = CountKnownDrawPosInSpob(UnwrapSnm1(envA2));
                    if (knownAfter != 0)
                        throw new Exception($"P0-1 FAIRNESS LEAK! Advisor A retained {knownAfter} known draw positions after shuffle!");

                    Console.WriteLine($"  PASS: beforeShuffle knownDrawPos={knownBefore} (shared with B={knownB}) -> afterShuffle+release knownDrawPos={knownAfter} (even with topCard still at live index 0!).");
                    checkedP01 = true;
                }
                catch (Exception ex)
                {
                    capturedEx = ex;
                }
            },
        };

        session.RunEpisode(new EpisodeSpec
        {
            Seed = "P01FAIR001",
            Characters = new[] { "IRONCLAD" },
            Ascension = 10,
            Scenario = new Scenario { Name = "p01-fairness", StopWhen = _ => checkedP01 || capturedEx != null },
        }, new RandomLegalPolicy(12345), new EpisodeOptions { MaxPolicyDecisions = 30 }, observer);

        if (capturedEx != null) throw new Exception("P0-1 test failed", capturedEx);
        if (!checkedP01) throw new Exception("P0-1 test never reached combat!");
    }

    private static void VerifyP12ByteForByteParity(HostSession session, ObsRuntime.Loaded loaded, IObservationAdapter adapter, string vocabDir)
    {
        Console.WriteLine("=== [4/4] Real-Engine Byte-for-Byte Adapter-vs-SpireHost Frame Parity ===");
        int[] flagPresets = new[] { 795, 6939, 16775963, 33553179 };
        string[] chars = new[] { "IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER", "FOOL" };

        Assembly adapterAsm = adapter.GetType().Assembly;
        Type instrType = adapterAsm.GetType("Modelib.Adapters.SpireNet.SpireNetInstrumentation")
            ?? throw new Exception("SpireNetInstrumentation type not found");
        MethodInfo getOrCreateDk = instrType.GetMethod("GetOrCreateDrawKnowledge", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new Exception("GetOrCreateDrawKnowledge not found");

        int totalFramesCompared = 0;
        int totalActionsMapped = 0;
        var kindCounts = new Dictionary<string, int>();

        for (int ci = 0; ci < chars.Length; ci++)
        {
            string ch = chars[ci];
            var hostEncoders = new Dictionary<int, ObsEncoder>();
            var adapterEncoders = new Dictionary<int, IObservationEncoder>();
            foreach (int rf in flagPresets)
            {
                hostEncoders[rf] = new ObsEncoder(loaded.Vocab, loaded.Templates)
                {
                    CatalogHash = loaded.CatalogHash,
                    Options = EncoderOptions.FromResetFlags(rf, viewMode: 0, viewSeat: -1),
                };
                using var doc = JsonDocument.Parse($"{{\"reset_flags\": {rf}, \"vocab_dir\": {JsonSerializer.Serialize(vocabDir)}}}");
                adapterEncoders[rf] = adapter.Open(doc.RootElement);
            }

            RunSession dummySession = (RunSession)RuntimeHelpers.GetUninitializedObject(typeof(RunSession));
            int stepCounter = 0;
            int decisionsChecked = 0;
            Exception? capturedEx = null;

            var obs = new CallbackObserver
            {
                OnDec = (ctx, d, _, auto) =>
                {
                    if (capturedEx != null || auto || decisionsChecked >= 25) return;
                    if (d.Kind is SpireDecisionKind.CardSelect or SpireDecisionKind.Terminal or SpireDecisionKind.Bundle
                        or SpireDecisionKind.Crystal or SpireDecisionKind.CardReward or SpireDecisionKind.Confirm)
                        return;
                    if (d.Kind == SpireDecisionKind.Treasure && d.SubKind != (int)TreasurePhase.Relic)
                        return;

                    try
                    {
                        Player me = ctx.Run.Players[0];
                        SetRewardsPending(d.Kind == SpireDecisionKind.Reward && d.Context is RewardContext rc
                            ? new PendingRewards(rc.Set, new HashSet<Reward>())
                            : null);

                        ModelibDecision md = BuildModelibDecision(d, me);
                        stepCounter++;
                        decisionsChecked++;
                        string kname = d.Kind.ToString();
                        kindCounts[kname] = kindCounts.GetValueOrDefault(kname) + 1;

                        ctx.DrawKnowledge.Clear();
                        object? adapterDk = getOrCreateDk.Invoke(null, new object[] { ctx.Run });
                        adapterDk?.GetType().GetMethod("Clear")?.Invoke(adapterDk, null);

                        foreach (int rf in flagPresets)
                        {
                            hostEncoders[rf].EncodeDecision(d, episodeId: 1, stepId: stepCounter, autoSteps: 0);
                            byte[] hostBytes = hostEncoders[rf].Payload.ToArray();

                            byte[] envBytes = adapterEncoders[rf].Encode(dummySession, md);
                            byte[] adapterBytes = UnwrapSnm1(envBytes, out JsonElement meta);

                            int unmappedSpire = meta.GetProperty("unmapped_spire_actions").GetArrayLength();
                            int unmappedModelib = meta.GetProperty("unmapped_modelib_choices").GetArrayLength();
                            if (unmappedSpire != 0 || unmappedModelib != 0)
                            {
                                throw new Exception(
                                    $"ACTION MAP MISMATCH char={ch} kind={d.Kind} step={stepCounter} rf={rf}: " +
                                    $"unmappedSpire={unmappedSpire}, unmappedModelib={unmappedModelib}, meta={meta}");
                            }
                            totalActionsMapped += meta.GetProperty("n_spire_actions").GetInt32();

                            ZeroHostUs(hostBytes);
                            ZeroHostUs(adapterBytes);

                            if (!hostBytes.AsSpan().SequenceEqual(adapterBytes))
                            {
                                string diag = DiagnoseSpobDiff(hostBytes, adapterBytes);
                                throw new Exception(
                                    $"PARITY MISMATCH char={ch} kind={d.Kind} step={stepCounter} rf={rf}: {diag}");
                            }
                            totalFramesCompared++;
                        }
                    }
                    catch (Exception ex)
                    {
                        capturedEx = ex;
                    }
                    finally
                    {
                        SetRewardsPending(null);
                    }
                },
            };

            session.RunEpisode(new EpisodeSpec
            {
                Seed = $"PARITY{ci:D2}TST01",
                Characters = new[] { ch },
                Ascension = 10,
                Scenario = new Scenario { Name = $"parity-{ch}", StopWhen = _ => decisionsChecked >= 25 || capturedEx != null },
            }, new RandomLegalPolicy(1000UL + (ulong)ci * 97), new EpisodeOptions { MaxPolicyDecisions = 80 }, obs);

            if (capturedEx != null) throw new Exception($"Parity failed for {ch}", capturedEx);
            if (decisionsChecked == 0)
                throw new Exception($"No decisions observed for character {ch}!");
        }

        string kindSummary = string.Join(", ", kindCounts.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));
        Console.WriteLine($"  PASS: {totalFramesCompared} / {totalFramesCompared} frames 100% BYTE-FOR-BYTE IDENTICAL across 6 roles x 4 reset_flags (795/6939/16775963/33553179)!");
        Console.WriteLine($"  Total mapped actions verified 1-to-1: {totalActionsMapped} (0 unmapped Spire, 0 unmapped Modelib)");
        Console.WriteLine($"  Decision kinds verified: {kindSummary}");
    }

    private static ModelibDecision BuildModelibDecision(SpireDecision d, Player me)
    {
        ModelibDecisionKind kind = d.Kind switch
        {
            SpireDecisionKind.Combat => ModelibDecisionKind.Combat,
            SpireDecisionKind.Map => ModelibDecisionKind.Map,
            SpireDecisionKind.Event => ModelibDecisionKind.Event,
            SpireDecisionKind.Rest => ModelibDecisionKind.RestSite,
            SpireDecisionKind.Shop => ModelibDecisionKind.Shop,
            SpireDecisionKind.Treasure => ModelibDecisionKind.Treasure,
            SpireDecisionKind.Reward => ModelibDecisionKind.Rewards,
            SpireDecisionKind.CardReward => ModelibDecisionKind.CardReward,
            SpireDecisionKind.Bundle => ModelibDecisionKind.Bundle,
            SpireDecisionKind.Crystal => ModelibDecisionKind.Minigame,
            _ => throw new NotSupportedException($"Unhandled SpireDecisionKind: {d.Kind}"),
        };
        var md = new ModelibDecision(kind);
        Func<Task> noop = () => Task.CompletedTask;
        foreach (LegalAction act in d.Actions)
        {
            switch (act.Verb)
            {
                case Verb.PlayCard:
                    md.Add(ModelibActionKind.PlayCard, "play", noop, a: act.Source.Card, b: act.Target.IsNone ? null : act.Target.Creature);
                    break;
                case Verb.EndTurn:
                    md.Add(ModelibActionKind.EndTurn, "end", noop);
                    break;
                case Verb.UsePotion:
                {
                    PotionModel? pot = act.Source.PotionOwner.PotionSlots[act.Source.Index];
                    object? tgt = !act.Target.IsNone ? act.Target.Creature : act.Payload;
                    md.Add(ModelibActionKind.UsePotion, "pot", noop, a: pot, b: tgt);
                    break;
                }
                case Verb.DiscardPotion:
                {
                    PotionModel? pot = act.Source.PotionOwner.PotionSlots[act.Source.Index];
                    md.Add(ModelibActionKind.DiscardPotion, "disc", noop, a: pot);
                    break;
                }
                case Verb.Travel:
                    md.Add(ModelibActionKind.MapMove, "map", noop, a: act.Source.MapPoint);
                    break;
                case Verb.PickOfferCard:
                    md.Add(ModelibActionKind.PickCardReward, "pick", noop, a: act.Source.Card);
                    break;
                case Verb.ChooseOption:
                    switch (act.Source.Kind)
                    {
                        case RefKind.EventOption:
                            md.Add(ModelibActionKind.EventOption, "ev", noop, a: act.Source.EventOption);
                            break;
                        case RefKind.RestOption:
                            md.Add(ModelibActionKind.RestOption, "rest", noop, a: act.Source.RestOption);
                            break;
                        case RefKind.Reward:
                            md.Add(ModelibActionKind.TakeReward, "rew", noop, a: act.Source.Reward);
                            break;
                        case RefKind.ShopEntry:
                        {
                            MerchantEntry e = act.Source.ShopEntry;
                            object? item = e switch
                            {
                                MerchantCardEntry ce => ce.CreationResult?.Card,
                                MerchantRelicEntry re => re.Model,
                                MerchantPotionEntry pe => pe.Model,
                                _ => e,
                            };
                            md.Add(ModelibActionKind.Buy, "buy", noop, a: item);
                            break;
                        }
                        case RefKind.CardRewardAlt:
                            md.Add(ModelibActionKind.CardRewardAlt, "alt", noop, key: act.Source.CardRewardAlt.OptionId);
                            break;
                        case RefKind.TreasureRelic:
                            md.Add(ModelibActionKind.PickRelic, "relic", noop, a: act.Source.Relic);
                            break;
                        default:
                            throw new NotSupportedException($"Unhandled ChooseOption RefKind: {act.Source.Kind}");
                    }
                    break;
                case Verb.Proceed:
                    md.Add(ModelibActionKind.Leave, "leave", noop);
                    break;
                case Verb.Skip:
                    md.Add(d.Kind == SpireDecisionKind.Treasure ? ModelibActionKind.SkipRelic : ModelibActionKind.Leave, "skip", noop);
                    break;
                default:
                    throw new NotSupportedException($"Unhandled Verb: {act.Verb}");
            }
        }
        return md;
    }

    private static void ZeroHostUs(byte[] spob)
    {
        if (spob.Length >= (Hd.HostUs + 1) * 4)
            BinaryPrimitives.WriteInt32LittleEndian(spob.AsSpan(Hd.HostUs * 4, 4), 0);
    }

    private static string DiagnoseSpobDiff(byte[] host, byte[] adapter)
    {
        int minLen = Math.Min(host.Length, adapter.Length);
        int firstDiff = -1;
        for (int i = 0; i < minLen; i++)
        {
            if (host[i] != adapter[i]) { firstDiff = i; break; }
        }
        var sb = new StringBuilder();
        sb.Append($"hostLen={host.Length} adapterLen={adapter.Length} firstDiffByte={firstDiff}");
        if (firstDiff >= 0 && firstDiff + 4 <= minLen)
        {
            int word = firstDiff / 4;
            int hv = BinaryPrimitives.ReadInt32LittleEndian(host.AsSpan(word * 4, 4));
            int av = BinaryPrimitives.ReadInt32LittleEndian(adapter.AsSpan(word * 4, 4));
            if (word < SchemaV1.HeaderLen)
                sb.Append($" (HEADER[{word}]: host={hv} adapter={av})");
            else if (word < SchemaV1.DirOffsetWords)
                sb.Append($" (GLOBAL[{word - SchemaV1.HeaderLen}]: host={hv} adapter={av})");
            else if (word < SchemaV1.DataOffsetWords)
            {
                int rel = word - SchemaV1.DirOffsetWords;
                int t = rel / SchemaV1.DirStride;
                int f = rel % SchemaV1.DirStride;
                sb.Append($" (DIR[{SchemaV1.TableNames[t]}].field{f}: host={hv} adapter={av})");
            }
            else
                sb.Append($" (word {word}: host={hv} adapter={av})");
        }
        return sb.ToString();
    }

    private static byte[] UnwrapSnm1(byte[] env) => UnwrapSnm1(env, out _);

    private static byte[] UnwrapSnm1(byte[] env, out JsonElement meta)
    {
        if (env.Length < 20 || Encoding.ASCII.GetString(env, 0, 4) != "SNM1")
            throw new Exception("Invalid SNM1 envelope");
        int frameLen = BinaryPrimitives.ReadInt32LittleEndian(env.AsSpan(12, 4));
        byte[] frame = env.AsSpan(16, frameLen).ToArray();
        int metaLen = BinaryPrimitives.ReadInt32LittleEndian(env.AsSpan(16 + frameLen, 4));
        using var doc = JsonDocument.Parse(env.AsMemory(20 + frameLen, metaLen));
        meta = doc.RootElement.Clone();
        return frame;
    }

    private static int CountKnownDrawPosInSpob(byte[] spob)
    {
        int dirOff = (SchemaV1.DirOffsetWords + T.Cards * SchemaV1.DirStride) * 4;
        int rows = BinaryPrimitives.ReadInt32LittleEndian(spob.AsSpan(dirOff + 4, 4));
        int cols = BinaryPrimitives.ReadInt32LittleEndian(spob.AsSpan(dirOff + 8, 4));
        int byteOff = BinaryPrimitives.ReadInt32LittleEndian(spob.AsSpan(dirOff + 12, 4));
        int count = 0;
        for (int r = 0; r < rows; r++)
        {
            int rowOff = byteOff + r * cols * 4;
            int zone = BinaryPrimitives.ReadInt32LittleEndian(spob.AsSpan(rowOff + CardC.Zone * 4, 4));
            int pos = BinaryPrimitives.ReadInt32LittleEndian(spob.AsSpan(rowOff + CardC.Pos * 4, 4));
            if (zone == SpireHost.Obs.Schema.Zone.Draw && pos >= 0) count++;
        }
        return count;
    }

    private static readonly PropertyInfo RewardsPendingProp =
        typeof(RewardsFlow).GetProperty("Pending", BindingFlags.Public | BindingFlags.Static)!;

    private static void SetRewardsPending(PendingRewards? value) => RewardsPendingProp.SetValue(null, value);
}
