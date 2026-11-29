using System;
using System.Collections.Generic;
using FDG.Data;
using FDG.Rules.Definitions;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;
using FDG.Rules.Tokens;
using NUnit.Framework;

namespace FDG.Tests
{
    // #308: the "Moved" token is stamped on EVERY unit that moves, but only a rule that tests it (3.5 Mobile
    // Artillery's defensive arm) makes it worth showing. TokenDefinition.VisibleOnlyWhenRead + the
    // TokenReadership walk decide that per BEARER, so the chip appears on the artillery piece and nowhere
    // else. These pin both halves: the readership walk, and the prominence it drives.
    [TestFixture]
    public class MovedTokenVisibilityTests
    {
        private GameDataStore _store = null!;

        [SetUp]
        public void SetUp() => _store = GameDataStore.GameDataStoreBuilder.GetDefault();

        // ── Prominence ────────────────────────────────────────────────────────────────────────────────

        [Test]
        public void MovedToken_OnAUnitWithNoRuleReadingIt_IsInvisible()
        {
            DataBinding<UnitData> unit = MakeUnit();
            Token moved = TokenDefinitionCatalog.Create(TokenType.MovedThisRound);

            Assert.That(TokenDisplay.ResolveProminence(moved, unit.GetValue()),
                Is.EqualTo(ETokenProminence.Invisible),
                "an ordinary unit that moved has nothing to learn from the chip.");
        }

        [Test]
        public void MovedToken_OnABearerWhoseRuleReadsIt_KeepsItsProminence()
        {
            DataBinding<UnitData> unit = MakeUnit();
            unit.GetValue().AttachRuleDefinition(HoldsPositionRule());
            Token moved = TokenDefinitionCatalog.Create(TokenType.MovedThisRound);

            Assert.That(TokenDisplay.ResolveProminence(moved, unit.GetValue()),
                Is.EqualTo(ETokenProminence.Normal),
                "the chip is the only visible explanation for why this unit's bonus switched off.");
        }

        [Test]
        public void MovedToken_WithNoBearerInHand_StaysVisible()
        {
            Token moved = TokenDefinitionCatalog.Create(TokenType.MovedThisRound);

            Assert.That(TokenDisplay.ResolveProminence(moved, bearer: null),
                Is.EqualTo(ETokenProminence.Normal),
                "a caller that can't prove the token is unread must not hide it.");
        }

        [Test]
        public void ATokenWithoutTheFlag_IgnoresReadership()
        {
            // Shaken means something to the player whether or not any rule the unit carries tests it.
            DataBinding<UnitData> unit = MakeUnit();
            Token shaken = TokenDefinitionCatalog.Create(TokenType.Shaken);

            Assert.That(TokenDisplay.ResolveProminence(shaken, unit.GetValue()),
                Is.EqualTo(ETokenProminence.FirstClass));
        }

        // ── Readership walk ───────────────────────────────────────────────────────────────────────────

        [Test]
        public void Readership_FindsATokenTestNestedInsideAndNot()
        {
            // 3.5 Mobile Artillery's shape (deleted by #436; 3.6 Artillery reads the same token): And(AttackedFromOverInches, Not(TokenPresent(Moved))).
            // A top-level type check would miss it, which is why the walk recurses.
            DataBinding<UnitData> unit = MakeUnit();
            unit.GetValue().AttachRuleDefinition(HoldsPositionRule());

            Assert.That(TokenReadership.IsReadByAnyRule(unit.GetValue(), TokenType.MovedThisRound), Is.True);
        }

        [Test]
        public void Readership_DoesNotMatchADifferentTokenType()
        {
            DataBinding<UnitData> unit = MakeUnit();
            unit.GetValue().AttachRuleDefinition(HoldsPositionRule());

            Assert.That(TokenReadership.IsReadByAnyRule(unit.GetValue(), TokenType.Fatigued), Is.False);
        }

        [Test]
        public void Readership_SeesAPerModelRule()
        {
            // #093 per-model rules: a champion upgrade holding the reader must light the unit's chip too.
            DataBinding<UnitData> unit = MakeUnit();
            unit.GetValue().ModelBindings[0].GetValue().AttachRuleDefinition(HoldsPositionRule());

            Assert.That(TokenReadership.IsReadByAnyRule(unit.GetValue(), TokenType.MovedThisRound), Is.True);
        }

        [Test]
        public void Readership_IgnoresARuleThatOnlyWritesTheToken()
        {
            // Stamping is not reading. If a granting effect counted, the movement stage's universal stamp
            // would make every token everywhere "read" and nothing would ever be hidden.
            DataBinding<UnitData> unit = MakeUnit();
            unit.GetValue().AttachRuleDefinition(new ResolvedRule("StampsMoved",
                new SpecialRuleDefinition("StampsMoved",
                    new[]
                    {
                        new HookEntry(EHookID.Movement_OnMoveResolved, new Condition.Always(),
                            new Effect.GrantToken(TokenType.MovedThisRound, new ValueSource.Literal(1),
                                new TokenClearTrigger.RoundEnd()),
                            ELifetime.ThisActivation),
                    },
                    Array.Empty<ActivatedAbility>()),
                Array.Empty<RuleArgument>()));

            Assert.That(TokenReadership.IsReadByAnyRule(unit.GetValue(), TokenType.MovedThisRound), Is.False);
        }

        [Test]
        public void Readership_IsFalseForANullBearer()
        {
            Assert.That(TokenReadership.IsReadByAnyRule(null, TokenType.MovedThisRound), Is.False);
        }

        // ── #479: readers held by grant ─────────────────────────────────────────────────────────────────
        // The 3.6.1 "haven't activated and moved" family made the token worth showing on far more units, and many of
        // them hold the reader by GRANT, not as an attached rule: Melee / Ranged Shrouding Aura (52 / 25 shipped refs),
        // Versatile Defense Aura (55), the Enhanced X Auras, the X Buffs, and Versatile Defense's own pick helpers.

        [Test]
        public void Readership_FollowsARuleGrantToken_ThroughTheResolver()
        {
            DataBinding<UnitData> unit = MakeUnit();
            unit.GetValue().Tokens.AddToken(new Token(TokenType.RuleGrant, 1, new TokenClearTrigger.ManualOnly(),
                Payload: new TokenPayload.RuleGrant("HoldsPosition", ELifetime.Aura)));
            RuleResolver resolver = ResolverWith(HoldsPositionRule().Definition);

            Assert.That(TokenReadership.IsReadByAnyRule(unit.GetValue(), TokenType.MovedThisRound, resolver), Is.True,
                "an aura-granted reader lights the chip");
            Assert.That(TokenReadership.IsReadByAnyRule(unit.GetValue(), TokenType.MovedThisRound), Is.False,
                "without a resolver only attached rules are walked, as before");
            Assert.That(TokenDisplay.ResolveProminence(TokenDefinitionCatalog.Create(TokenType.MovedThisRound),
                unit.GetValue(), resolver), Is.EqualTo(ETokenProminence.Normal));
        }

        [Test]
        public void Readership_FollowsAnAuraTheUnitsOwnRuleGrants()
        {
            // "Melee Shrouding Aura": the hero's rule is only the aura; the reader is the rule it grants.
            DataBinding<UnitData> unit = MakeUnit();
            unit.GetValue().ModelBindings[0].GetValue().AttachRuleDefinition(new ResolvedRule("HoldsPosition Aura",
                new SpecialRuleDefinition("HoldsPosition Aura",
                    new[]
                    {
                        new HookEntry(EHookID.Lifecycle_OnUnitCreated, new Condition.Always(),
                            new Effect.Aura("HoldsPosition"), ELifetime.UntilEndOfGame),
                    },
                    Array.Empty<ActivatedAbility>()),
                Array.Empty<RuleArgument>()));

            Assert.That(TokenReadership.IsReadByAnyRule(unit.GetValue(), TokenType.MovedThisRound,
                ResolverWith(HoldsPositionRule().Definition)), Is.True);
        }

        [Test]
        public void Readership_FollowsASelfPickHelper_AndIgnoresAFriendGrant()
        {
            // Versatile Defense: the rule is two self AddRule picks; the helpers read the token. A Buff that grants
            // the reader to ANOTHER unit does not make the bearer a reader.
            SpecialRuleDefinition Picker(ETargetAffinity affinity) => new("Picker",
                Array.Empty<HookEntry>(),
                new[]
                {
                    new ActivatedAbility(EHookID.Activation_OnActivationStart, new Cost.OncePerActivation(),
                        new TargetSelector(affinity == ETargetAffinity.Self ? 0f : 12f, 1, 1, affinity,
                            RequireLineOfSight: false),
                        new Effect.AddRule("HoldsPosition", ELifetime.UntilNextActivation), new Condition.Always()),
                });
            RuleResolver resolver = ResolverWith(HoldsPositionRule().Definition);

            DataBinding<UnitData> self = MakeUnit();
            self.GetValue().AttachRuleDefinition(new ResolvedRule("Picker", Picker(ETargetAffinity.Self), Array.Empty<RuleArgument>()));
            DataBinding<UnitData> buffer = MakeUnit();
            buffer.GetValue().AttachRuleDefinition(new ResolvedRule("Picker", Picker(ETargetAffinity.Friend), Array.Empty<RuleArgument>()));

            Assert.That(TokenReadership.IsReadByAnyRule(self.GetValue(), TokenType.MovedThisRound, resolver), Is.True);
            Assert.That(TokenReadership.IsReadByAnyRule(buffer.GetValue(), TokenType.MovedThisRound, resolver), Is.False);
        }

        private static RuleResolver ResolverWith(SpecialRuleDefinition definition)
        {
            var resolver = new RuleResolver();
            resolver.RegisterOrReplace(definition);
            return resolver;
        }

        // 3.5 Mobile Artillery's defensive arm (a token reader of the same shape as 3.6 Artillery's), authored locally so the test doesn't depend on shipped book
        // data: "as long as this unit hasn't moved this round, enemies shooting it from over 9in get -2".
        private static ResolvedRule HoldsPositionRule() =>
            new("HoldsPosition",
                new SpecialRuleDefinition("HoldsPosition",
                    new[]
                    {
                        new HookEntry(EHookID.Shooting_OnHitRollModifier,
                            new Condition.And(
                                new Condition.AttackedFromOverInches(9f),
                                new Condition.Not(new Condition.TokenPresent(TokenType.MovedThisRound))),
                            new Effect.RollModifier(ERollKind.Hit, -2),
                            ELifetime.ThisAttack, ERuleSeat.Subject),
                    },
                    Array.Empty<ActivatedAbility>()),
                Array.Empty<RuleArgument>());

        private DataBinding<UnitData> MakeUnit()
        {
            var model = new ModelData(baseRadiusInches: 0.5f, weapons: new List<Weapon>(),
                initialPosition: new Position(0, 0), gameDataStore: _store);
            var modelBindings = new List<DataBinding<ModelData>>
            {
                _store.GetDataBinding<ModelData>(_store.Create(model)),
            };
            var unit = new UnitData(new PlayerID(Guid.NewGuid()), "Tester", quality: 4, defense: 4,
                modelBindings: modelBindings);
            return _store.GetDataBinding<UnitData>(_store.Create(unit));
        }
    }
}
