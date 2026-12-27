using System;
using System.Collections.Generic;
using BotTheSpire.Brain;
using BotTheSpire.Driver.Agency;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class AccountableAgencyTests
{
    private static readonly string[] BannedSycophancyOrApology =
    {
        "sorry",
        "my bad",
        "apologize",
        "apologies",
        "forgive",
        "oops",
        "my mistake",
        "i'll do better",
        "won't happen again",
        "great point",
        "good catch",
        "you're right",
        "as a teammate",
        "happy to help",
    };

    private static readonly string[] BannedEngineJargon =
    {
        "pwin",
        "Δpwin",
        "logit",
        "[CMD:",
        "[SILENT]",
        "CTX:",
    };

    // =========================================================================
    //  Beat 2: ActionEpisodeBuffer — Ring Buffer, Salience Retrieval & Defense
    // =========================================================================

    [Fact]
    public void ActionEpisodeBuffer_Fixed8SlotRingEvictsOldestAndIsolatesSeats()
    {
        var buf = new ActionEpisodeBuffer();

        for (int i = 1; i <= 12; i++)
        {
            buf.Record(new ActionEpisode
            {
                Act = 1,
                Floor = i,
                Turn = i,
                SeatIndex = 1,
                BotName = "Silent",
                PlayedSummary = $"Move #{i}",
                SkippedAlternative = "Strike",
                CauseCode = ActionCauseCode.OptimalPlay,
                Hp = 50,
                MaxHp = 70,
                TimestampMs = (ulong)(i * 1000),
            });
        }

        buf.Record(new ActionEpisode
        {
            Act = 1,
            Floor = 3,
            Turn = 1,
            SeatIndex = 2,
            BotName = "Defect",
            PlayedSummary = "Claw",
            CauseCode = ActionCauseCode.QuirkObsession,
            Hp = 60,
            MaxHp = 75,
            TimestampMs = 5000UL,
        });

        Assert.Equal(ActionEpisodeBuffer.SlotsPerSeat, buf.GetCount(1));
        Assert.Equal(1, buf.GetCount(2));
        Assert.Equal(0, buf.GetCount(3));

        ActionEpisode[] newestFirst = buf.GetEpisodesNewestFirst(1);
        Assert.Equal(8, newestFirst.Length);
        Assert.Equal("Move #12", newestFirst[0].PlayedSummary);
        Assert.Equal("Move #5", newestFirst[7].PlayedSummary);
        Assert.DoesNotContain(newestFirst, e => e.PlayedSummary is "Move #1" or "Move #2" or "Move #3" or "Move #4");
    }

    [Fact]
    public void ActionEpisodeBuffer_QueryMatchedSalienceMatchesBlockOverOlderAndNewerStrikes()
    {
        var buf = new ActionEpisodeBuffer();

        // Older Strike
        buf.Record(new ActionEpisode
        {
            Act = 1,
            Floor = 6,
            Turn = 1,
            SeatIndex = 1,
            BotName = "Silent",
            PlayedSummary = "Strike (Gremlin Nob)",
            SkippedAlternative = "Defend",
            CauseCode = ActionCauseCode.OptimalPlay,
            Hp = 40,
            MaxHp = 75,
            IncomingDmg = 8,
            DeltaPwinPp = 0.0f,
            TimestampMs = 10_000UL,
        });

        // Salient 3x Defend (SelfPreservation silent crime)
        buf.Record(new ActionEpisode
        {
            Act = 1,
            Floor = 6,
            Turn = 2,
            SeatIndex = 1,
            BotName = "Silent",
            PlayedSummary = "3x Defend",
            SkippedAlternative = "Strike (Gremlin Nob)",
            CauseCode = ActionCauseCode.SelfPreservation,
            Hp = 14,
            MaxHp = 75,
            IncomingDmg = 22,
            DeltaPwinPp = -4.2f,
            WasSilentCrime = true,
            TimestampMs = 15_000UL,
        });

        // Slightly newer routine Strike
        buf.Record(new ActionEpisode
        {
            Act = 1,
            Floor = 6,
            Turn = 3,
            SeatIndex = 1,
            BotName = "Silent",
            PlayedSummary = "Neutralize (Gremlin Nob)",
            SkippedAlternative = "",
            CauseCode = ActionCauseCode.OptimalPlay,
            Hp = 14,
            MaxHp = 75,
            IncomingDmg = 0,
            DeltaPwinPp = 0.0f,
            TimestampMs = 19_000UL,
        });

        ActionEpisode? matched = buf.RetrieveMostRelevantEpisode(1, "why block", nowMs: 22_000UL);
        Assert.True(matched.HasValue);
        Assert.Equal("3x Defend", matched!.Value.PlayedSummary);
        Assert.Equal(ActionCauseCode.SelfPreservation, matched.Value.CauseCode);

        // Generic interrogation ("wtf" / "?") should also surface the high-salience silent crime
        ActionEpisode? genericMatch = buf.RetrieveMostRelevantEpisode(1, "wtf", nowMs: 22_000UL);
        Assert.True(genericMatch.HasValue);
        Assert.Equal("3x Defend", genericMatch!.Value.PlayedSummary);
    }

    [Fact]
    public void ActionEpisodeBuffer_PotionQueryMatchesPotionEpisodeAcrossSeats()
    {
        var buf = new ActionEpisodeBuffer();

        buf.Record(new ActionEpisode
        {
            Act = 1,
            Floor = 8,
            Turn = 2,
            SeatIndex = 1,
            BotName = "Silent",
            PlayedSummary = "Strike (Lagavulin)",
            CauseCode = ActionCauseCode.OptimalPlay,
            Hp = 50,
            MaxHp = 70,
            TimestampMs = 20_000UL,
        });

        buf.Record(new ActionEpisode
        {
            Act = 1,
            Floor = 8,
            Turn = 2,
            SeatIndex = 2,
            BotName = "Defect",
            PlayedSummary = "Fire Potion (Louse)",
            SkippedAlternative = "Save Potion",
            CauseCode = ActionCauseCode.HubrisSpike,
            Hp = 61,
            MaxHp = 75,
            IncomingDmg = 6,
            DeltaPwinPp = -5.5f,
            WasSilentCrime = true,
            TimestampMs = 18_000UL,
        });

        ActionEpisode? found = buf.RetrieveMostRelevantAcrossSeats(
            new[] { 1, 2, 3 },
            "why did you use pot",
            nowMs: 25_000UL,
            out int matchedSeat);

        Assert.True(found.HasValue);
        Assert.Equal(2, matchedSeat);
        Assert.Contains("Fire Potion", found!.Value.PlayedSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("why did you block", true)]
    [InlineData("why didn't you attack", true)]
    [InlineData("why did you use pot", true)]
    [InlineData("wtf", true)]
    [InlineData("bro why", true)]
    [InlineData("what was that", true)]
    [InlineData("?", true)]
    [InlineData("Silent??", true)]
    [InlineData("focus left", false)]
    [InlineData("save pot", false)]
    [InlineData("use pot", false)]
    [InlineData("aggro", false)]
    [InlineData("gg", false)]
    [InlineData("wait", false)]
    public void ActionEpisodeBuffer_IsInterrogationQueryClassifiesCleanly(string chat, bool expected)
    {
        Assert.Equal(expected, ActionEpisodeBuffer.IsInterrogationQuery(chat));
    }

    [Fact]
    public void BuildGroundedDefenseReply_CitesRealHpAndActionWithZeroSycophancyOrJargon()
    {
        ActionCauseCode[] allCauses =
        {
            ActionCauseCode.SelfPreservation,
            ActionCauseCode.HubrisSpike,
            ActionCauseCode.LethalChase,
            ActionCauseCode.PotionHoard,
            ActionCauseCode.QuirkObsession,
            ActionCauseCode.TeamSynergy,
            ActionCauseCode.OptimalPlay,
        };
        string[] personalities = { "Balanced", "Stoic", "Gremlin", "Tryhard", "HypeMan" };

        foreach (ActionCauseCode cause in allCauses)
        {
            ActionEpisode ep = new ActionEpisode
            {
                Act = 1,
                Floor = 7,
                Turn = 3,
                SeatIndex = 1,
                BotName = "Silent",
                PlayedSummary = "3x Defend",
                SkippedAlternative = "Strike",
                CauseCode = cause,
                Hp = 14,
                MaxHp = 75,
                IncomingDmg = 22,
                DeltaPwinPp = -3.8f,
                WasSilentCrime = true,
                TimestampMs = 10_000UL,
            };

            foreach (string pers in personalities)
            {
                string reply = ActionEpisodeBuffer.BuildGroundedDefenseReply(
                    ep,
                    pers,
                    quirk: "trusts claw over actual math");

                Assert.False(string.IsNullOrWhiteSpace(reply));
                Assert.Contains("3x Defend", reply, StringComparison.OrdinalIgnoreCase);

                if (cause != ActionCauseCode.LethalChase)
                {
                    Assert.Contains("14/75", reply, StringComparison.Ordinal);
                }

                if (cause == ActionCauseCode.SelfPreservation)
                {
                    Assert.Contains("22", reply, StringComparison.Ordinal);
                }

                if (pers == "Stoic")
                {
                    Assert.DoesNotContain("!", reply, StringComparison.Ordinal);
                }

                string lower = reply.ToLowerInvariant();
                foreach (string banned in BannedSycophancyOrApology)
                {
                    Assert.DoesNotContain(banned, lower, StringComparison.Ordinal);
                }
                foreach (string jargon in BannedEngineJargon)
                {
                    Assert.DoesNotContain(jargon.ToLowerInvariant(), lower, StringComparison.Ordinal);
                }
            }

            string promptCtx = ActionEpisodeBuffer.FormatEpisodePromptContext(ep);
            Assert.StartsWith("EP: took=3x Defend", promptCtx, StringComparison.Ordinal);
            Assert.Contains("hp=14/75", promptCtx, StringComparison.Ordinal);
            Assert.Contains("inc=22", promptCtx, StringComparison.Ordinal);
            Assert.Contains("silent_crime=1", promptCtx, StringComparison.Ordinal);
        }
    }

    // =========================================================================
    //  Beat 3: NegotiationGate — Safe-Mode Invariant, Escalation & Relationships
    // =========================================================================

    [Fact]
    public void NegotiationGate_SafeModeInvariant_ZeroRefusalsOnUrgentAsksAcross500Trials()
    {
        var rng = new Random(1337);

        for (int trial = 0; trial < 500; trial++)
        {
            var gate = new NegotiationGate();
            int chaos = (trial % 2 == 0) ? BotSoul.ChaosSubtle : BotSoul.ChaosOff;

            var req = new NegotiationRequest
            {
                SeatIndex = 1,
                DirectiveKind = DirectiveKind.UsePotions,
                BotName = "Silent",
                Personality = "Gremlin",
                OceanTag = "O:high C:low E:high A:low N:high",
                Quirk = "hoards potions until act 3",
                RelationshipScore = -5f, // maximum rivalry!
                MoodTilt = 1.0f,         // maximum tilt!
                Urgency = 0.85f,         // >= 0.7f lethal/urgent!
                ChaosLevel = chaos,
                SafeMode = true,
                BotHp = 28,
                BotMaxHp = 70,
                HumanHp = 9,
                HumanMaxHp = 80,
                NowMs = 10_000UL,
            };

            NegotiationDecision dec = gate.Evaluate(in req, rng);

            Assert.NotEqual(NegotiationOutcome.Refuse, dec.Outcome);
            Assert.True(dec.ApplyMechanicalDirective, $"Trial {trial} failed to apply mechanical directive in SafeMode!");
            Assert.True(
                dec.Outcome is NegotiationOutcome.GrumbledComply or NegotiationOutcome.Comply or NegotiationOutcome.CounterMend,
                $"Unexpected outcome {dec.Outcome}");
        }
    }

    [Fact]
    public void NegotiationGate_Step1RefusalFlipsToComplianceOnStep2EscalationWithin18s()
    {
        // Across 100 seeded trials, a spicy potion-hoarder rival refuses Step 1 at low urgency
        // and flips to GrumbledComply / CounterMend on Step 2 escalated pushback within 18s!
        var rng = new Random(2026);
        int step1Refusals = 0;
        int step2Flips = 0;

        for (int i = 0; i < 100; i++)
        {
            var gate = new NegotiationGate();

            var ask1 = new NegotiationRequest
            {
                SeatIndex = 1,
                DirectiveKind = DirectiveKind.UsePotions,
                BotName = "Defect",
                Personality = "Tryhard",
                OceanTag = "O:low C:high E:med A:low N:high",
                Quirk = "hoards potions until act 3",
                RelationshipScore = -2f,
                MoodTilt = 0.4f,
                Urgency = 0.15f,
                ChaosLevel = BotSoul.ChaosSpicy,
                SafeMode = false,
                NowMs = 10_000UL,
            };

            NegotiationDecision dec1 = gate.Evaluate(in ask1, rng);
            Assert.Equal(1, dec1.EscalationStep);

            if (dec1.Outcome == NegotiationOutcome.Refuse)
            {
                step1Refusals++;
                Assert.False(dec1.ApplyMechanicalDirective);
                Assert.True(gate.GetPending(1).IsActive);
                Assert.Equal(1, gate.GetPending(1).AskCount);

                // Player pushes back 5s later ("bro we're literally dying, use it") -> within 18s window!
                var ask2 = new NegotiationRequest
                {
                    SeatIndex = 1,
                    DirectiveKind = DirectiveKind.UsePotions,
                    BotName = "Defect",
                    Personality = "Tryhard",
                    OceanTag = "O:low C:high E:med A:low N:high",
                    Quirk = "hoards potions until act 3",
                    RelationshipScore = -2f,
                    MoodTilt = 0.4f,
                    Urgency = 0.85f,
                    ChaosLevel = BotSoul.ChaosSpicy,
                    SafeMode = false,
                    NowMs = 15_000UL, // +5s <= 18s
                };

                NegotiationDecision dec2 = gate.Evaluate(in ask2, rng);
                Assert.Equal(2, dec2.EscalationStep);
                Assert.True(dec2.ComplianceProbability > dec1.ComplianceProbability + 0.45f);
                if (dec2.ApplyMechanicalDirective)
                {
                    step2Flips++;
                    Assert.True(dec2.Outcome is NegotiationOutcome.GrumbledComply or NegotiationOutcome.CounterMend);
                }
            }
        }

        Assert.True(step1Refusals >= 70, $"Expected strong Step-1 pushback rate, got {step1Refusals}/100");
        Assert.True(step2Flips >= (int)(step1Refusals * 0.65), $"Expected strong Step-2 compliance flip rate, got {step2Flips}/{step1Refusals}");
    }

    [Fact]
    public void NegotiationGate_EscalationWindowExpiresAfter18Seconds()
    {
        var gate = new NegotiationGate();
        var rng = new Random(99);

        var req1 = new NegotiationRequest
        {
            SeatIndex = 2,
            DirectiveKind = DirectiveKind.UsePotions,
            Personality = "Gremlin",
            OceanTag = "O:high C:low E:high A:low N:high",
            Quirk = "hoards potions until act 3",
            RelationshipScore = -5f,
            MoodTilt = 0.8f,
            Urgency = 0.05f,
            ChaosLevel = BotSoul.ChaosFullGremlin,
            SafeMode = false,
            NowMs = 10_000UL,
        };
        NegotiationDecision d1 = gate.Evaluate(in req1, rng);
        Assert.Equal(1, d1.EscalationStep);

        // 20 seconds later (> 18s window) resets back to EscalationStep 1
        var reqLate = req1 with { NowMs = 30_000UL };
        NegotiationDecision dLate = gate.Evaluate(in reqLate, rng);
        Assert.Equal(1, dLate.EscalationStep);
    }

    [Fact]
    public void NegotiationGate_BromanceCompliesSignificantlyMoreThanRivalry()
    {
        var rng = new Random(4242);
        int bromanceComply = 0;
        int rivalryComply = 0;
        float bromanceP = 0f;
        float rivalryP = 0f;

        for (int i = 0; i < 300; i++)
        {
            var gateB = new NegotiationGate();
            var reqB = new NegotiationRequest
            {
                SeatIndex = 1,
                DirectiveKind = DirectiveKind.PlaySafe,
                Personality = "Balanced",
                OceanTag = "O:med C:med E:med A:med N:low",
                RelationshipScore = +4f, // Bromance
                Urgency = 0.25f,
                ChaosLevel = BotSoul.ChaosSpicy,
                SafeMode = false,
                NowMs = 10_000UL,
            };
            NegotiationDecision db = gateB.Evaluate(in reqB, rng);
            bromanceP = db.ComplianceProbability;
            if (db.ApplyMechanicalDirective) bromanceComply++;

            var gateR = new NegotiationGate();
            var reqR = reqB with { RelationshipScore = -4f }; // Rivalry
            NegotiationDecision dr = gateR.Evaluate(in reqR, rng);
            rivalryP = dr.ComplianceProbability;
            if (dr.ApplyMechanicalDirective) rivalryComply++;
        }

        Assert.True(bromanceP > rivalryP + 0.30f, $"Expected Bromance P ({bromanceP:F2}) >> Rivalry P ({rivalryP:F2})");
        Assert.True(bromanceComply > rivalryComply + 80, $"Expected Bromance ({bromanceComply}/300) >> Rivalry ({rivalryComply}/300)");
    }

    [Fact]
    public void NegotiationGate_AllOutcomesEmitDeadpanNonSycophanticRepliesAndPromptContext()
    {
        NegotiationOutcome[] outcomes =
        {
            NegotiationOutcome.Comply,
            NegotiationOutcome.GrumbledComply,
            NegotiationOutcome.Refuse,
            NegotiationOutcome.CounterMend,
        };
        DirectiveKind[] kinds =
        {
            DirectiveKind.UsePotions,
            DirectiveKind.SavePotions,
            DirectiveKind.FocusTarget,
            DirectiveKind.GoAggressive,
            DirectiveKind.PlaySafe,
            DirectiveKind.MendMe,
        };
        string[] personalities = { "Balanced", "Stoic", "Gremlin", "Tryhard", "HypeMan" };

        foreach (NegotiationOutcome outcome in outcomes)
        {
            foreach (DirectiveKind kind in kinds)
            {
                foreach (string pers in personalities)
                {
                    var req = new NegotiationRequest
                    {
                        SeatIndex = 1,
                        DirectiveKind = kind,
                        BotName = "Ironclad",
                        Personality = pers,
                        Quirk = "hoards potions until act 3",
                        RelationshipScore = -2f,
                        Urgency = 0.5f,
                        BotHp = 18,
                        BotMaxHp = 75,
                        TargetContext = "Gremlin Nob",
                        NowMs = 10_000UL,
                    };

                    string reply = NegotiationGate.BuildNegotiationReply(in req, outcome, escalationStep: 2);
                    Assert.False(string.IsNullOrWhiteSpace(reply));
                    if (pers == "Stoic") Assert.DoesNotContain("!", reply, StringComparison.Ordinal);

                    string lower = reply.ToLowerInvariant();
                    foreach (string banned in BannedSycophancyOrApology)
                    {
                        Assert.DoesNotContain(banned, lower, StringComparison.Ordinal);
                    }
                    foreach (string jargon in BannedEngineJargon)
                    {
                        Assert.DoesNotContain(jargon.ToLowerInvariant(), lower, StringComparison.Ordinal);
                    }

                    string ctx = NegotiationGate.FormatNegotiatePromptContext(in req, outcome, 2, 0.72f, wasSafeModeClamped: false);
                    Assert.StartsWith("NEGOTIATE: dir=", ctx, StringComparison.Ordinal);
                    Assert.Contains("step=2", ctx, StringComparison.Ordinal);
                }
            }
        }
    }

    // =========================================================================
    //  Beat 1: TelegraphPolicy — High-E Telegraphs vs. Low-E Silent Crimes
    // =========================================================================

    [Fact]
    public void TelegraphPolicy_HighExtraversionTelegraphsBigSpikesWhileLowExtraversionCommitsSilentCrimes()
    {
        float pHighE = TelegraphPolicy.ComputeTelegraphProbability("O:high C:low E:high A:high N:med", "HypeMan", moodTilt: 0f);
        float pLowE = TelegraphPolicy.ComputeTelegraphProbability("O:low C:high E:low A:med N:low", "Stoic", moodTilt: 0f);
        float pTilted = TelegraphPolicy.ComputeTelegraphProbability("O:high C:low E:high A:low N:med", "Gremlin", moodTilt: 0.9f);

        Assert.True(pHighE > 0.75f, $"Expected High-E telegraph prob > 0.75, got {pHighE:F2}");
        Assert.True(pLowE < 0.25f, $"Expected Low-E telegraph prob < 0.25, got {pLowE:F2}");
        Assert.True(pTilted < pHighE, "Tilt should suppress telegraphing in favor of silent crimes.");

        var rng = new Random(777);
        int highETelegraphs = 0;
        int lowESilentCrimes = 0;

        for (int i = 0; i < 300; i++)
        {
            TelegraphDecision dHigh = TelegraphPolicy.Evaluate(new TelegraphEvaluationInput
            {
                Personality = "HypeMan",
                OceanTag = "O:high C:low E:high A:high N:med",
                MoodTilt = 0f,
                IsImpulsePlay = true,
                ImpulseMagnitude = 0.8f,
                ActionSummary = "Fire Potion",
                Hp = 45,
                MaxHp = 75,
            }, rng);

            if (dHigh.Kind == TelegraphDecisionKind.Telegraph)
            {
                highETelegraphs++;
                Assert.Equal(TelegraphPolicy.DefaultCounterPingWindowMs, dHigh.CounterPingWindowMs);
                Assert.False(dHigh.MarkSilentCrime);
                Assert.False(string.IsNullOrWhiteSpace(dHigh.TelegraphLine));
            }

            TelegraphDecision dLow = TelegraphPolicy.Evaluate(new TelegraphEvaluationInput
            {
                Personality = "Stoic",
                OceanTag = "O:low C:high E:low A:med N:low",
                MoodTilt = 0.2f,
                IsImpulsePlay = true,
                ImpulseMagnitude = 0.8f,
                ActionSummary = "3x Defend",
                Hp = 18,
                MaxHp = 75,
            }, rng);

            if (dLow.Kind == TelegraphDecisionKind.SilentCrime)
            {
                lowESilentCrimes++;
                Assert.Equal(0UL, dLow.CounterPingWindowMs);
                Assert.True(dLow.MarkSilentCrime);
                Assert.Equal("", dLow.TelegraphLine);
            }
        }

        Assert.True(highETelegraphs >= 220, $"Expected High-E to telegraph most spikes, got {highETelegraphs}/300");
        Assert.True(lowESilentCrimes >= 220, $"Expected Low-E to commit mostly silent crimes, got {lowESilentCrimes}/300");
    }

    [Fact]
    public void TelegraphPolicy_NormalNonImpulsePlaySkipsTelegraphAndSilentCrime()
    {
        TelegraphDecision d = TelegraphPolicy.Evaluate(new TelegraphEvaluationInput
        {
            Personality = "Gremlin",
            OceanTag = "O:high C:low E:high A:low N:med",
            IsImpulsePlay = false,
            ImpulseMagnitude = 0.05f,
            ActionSummary = "Strike",
        }, new Random(1));

        Assert.Equal(TelegraphDecisionKind.NormalPlay, d.Kind);
        Assert.Equal(0UL, d.CounterPingWindowMs);
        Assert.False(d.MarkSilentCrime);
        Assert.Equal("", d.TelegraphLine);
    }

    [Theory]
    [InlineData("no", true)]
    [InlineData("stop", true)]
    [InlineData("don't", true)]
    [InlineData("wait", true)]
    [InlineData("abort", true)]
    [InlineData("no save it", true)]
    [InlineData("gg", false)]
    [InlineData("nice", false)]
    [InlineData("focus left", false)]
    public void TelegraphPolicy_AbortCounterPingDetection(string text, bool expected)
    {
        Assert.Equal(expected, TelegraphPolicy.IsAbortCounterPingText(text));
    }
}
