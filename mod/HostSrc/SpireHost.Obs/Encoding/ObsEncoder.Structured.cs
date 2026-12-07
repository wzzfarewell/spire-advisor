using System.Collections.Generic;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Events;
using SpireHost.Driver;
using SpireHost.Obs.Schema;
using SpireHost.Obs.Vocab;

namespace SpireHost.Obs.Encoding;

/// <summary>
/// Structured public entity references (trailer table 20, STRUCT_REF) for event option relic roles
/// gated behind ResetFlag.StructuredRefs (bit 12) AND ResetFlag.Calc4Truth (bit 24).
///
/// Strictly read-only, zero RNG consumption (reads RelicTrader backing fields directly without invoking
/// lazy getters), and leaves legacy REFS (table 13) completely untouched.
/// </summary>
public sealed partial class ObsEncoder
{
    private void EncodeEventStructRefs(EventModel? ev, EventOptionInfo b, int optRow)
    {
        if (!Options.StructuredRefs || !Options.Calc4Truth || ev == null)
        {
            return;
        }
        if (ev is RelicTrader rt)
        {
            int idx = b.TextKey switch
            {
                "RELIC_TRADER.pages.INITIAL.options.TOP" => 0,
                "RELIC_TRADER.pages.INITIAL.options.MIDDLE" => 1,
                "RELIC_TRADER.pages.INITIAL.options.BOTTOM" => 2,
                _ => -1,
            };
            if (idx >= 0)
            {
                IReadOnlyList<RelicModel>? owned = rt._ownedRelics;
                if (owned != null && idx < owned.Count)
                {
                    int loseId = _v.Model("relic", owned[idx]);
                    if (loseId > VocabSet.PadId)
                    {
                        _w.AddStructRef(T.Options, optRow, StructRefRole.EventLoseRelic, loseId, 0, 0, 1);
                    }
                }
                IReadOnlyList<RelicModel>? offered = rt._newRelics;
                if (offered != null && idx < offered.Count)
                {
                    int gainId = _v.Model("relic", offered[idx]);
                    if (gainId > VocabSet.PadId)
                    {
                        _w.AddStructRef(T.Options, optRow, StructRefRole.EventGainRelic, gainId, 0, 0, 1);
                    }
                }
            }
        }
        else if (ev is WuppyInTrouble)
        {
            if (b.TextKey is "WUPPY_IN_TROUBLE.pages.INITIAL.options.HELP_IMMEDIATELY"
                or "WUPPY_IN_TROUBLE.pages.INITIAL.options.BE_CAUTIOUS")
            {
                int wuppyId = _v.Id("relic", "WUPPY");
                if (wuppyId > VocabSet.PadId)
                {
                    _w.AddStructRef(T.Options, optRow, StructRefRole.EventGainRelic, wuppyId, 0, 0, 1);
                }
            }
        }
        else if (ev is TeaMaster)
        {
            string? relicEntry = b.TextKey switch
            {
                "TEA_MASTER.pages.INITIAL.options.BONE_TEA" => "BONE_TEA",
                "TEA_MASTER.pages.INITIAL.options.EMBER_TEA" => "EMBER_TEA",
                "TEA_MASTER.pages.INITIAL.options.TEA_OF_DISCOURTESY" => "TEA_OF_DISCOURTESY",
                _ => null,
            };
            if (relicEntry != null)
            {
                int relId = _v.Id("relic", relicEntry);
                if (relId > VocabSet.PadId)
                {
                    _w.AddStructRef(T.Options, optRow, StructRefRole.EventGainRelic, relId, 0, 0, 1);
                }
            }
        }
        else if (ev is ThermaeNonupeipe tn)
        {
            if (b.TextKey == "THERMAE_NONUPEIPE.pages.INITIAL.options.DRINK_WATERS")
            {
                RelicModel? drink = tn._drinkRelic;
                if (drink == null)
                {
                    for (int m = 0; m < b.Models.Count; m++)
                    {
                        if (b.Models[m] is RelicModel rm)
                        {
                            drink = rm;
                            break;
                        }
                    }
                }
                if (drink != null)
                {
                    int relId = _v.Model("relic", drink);
                    if (relId > VocabSet.PadId)
                    {
                        _w.AddStructRef(T.Options, optRow, StructRefRole.EventGainRelic, relId, 0, 0, 1);
                    }
                }
            }
            else
            {
                string? relicEntry = b.TextKey switch
                {
                    "THERMAE_NONUPEIPE.pages.INITIAL.options.THERMAL_BATHS" => "BATH_TOWEL",
                    "THERMAE_NONUPEIPE.pages.INITIAL.options.PRIVATE_OASIS" => "BATH_ROBES",
                    _ => null,
                };
                if (relicEntry != null)
                {
                    int relId = _v.Id("relic", relicEntry);
                    if (relId > VocabSet.PadId)
                    {
                        _w.AddStructRef(T.Options, optRow, StructRefRole.EventGainRelic, relId, 0, 0, 1);
                    }
                }
            }
        }
        else if (ev is RanwidTheElder)
        {
            if (b.TextKey == "RANWID_THE_ELDER.pages.INITIAL.options.RELIC")
            {
                for (int m = 0; m < b.Models.Count; m++)
                {
                    if (b.Models[m] is RelicModel loseRelic)
                    {
                        int loseId = _v.Model("relic", loseRelic);
                        if (loseId > VocabSet.PadId)
                        {
                            _w.AddStructRef(T.Options, optRow, StructRefRole.EventLoseRelic, loseId, 0, 0, 1);
                        }
                        break;
                    }
                }
            }
        }
    }
}
