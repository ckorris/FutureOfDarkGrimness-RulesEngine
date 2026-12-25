using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.Rules.Definitions;
using FDG.Rules.Foundation;
using FDG.StageResolution;
using FDG.Stages;
using FDG.StageResolution.Requests;
using FDG.Utilities;

namespace FDG.Ai.Tactician.Resolvers
{
    /// <summary>
    /// #103 cast-assist policy (#191 A5): one token shifts the cast's 4+ threshold one face, so
    /// it buys 1/6 of the spell's expected effect - boosting a friendly cast or denying an enemy
    /// one alike (the solo bot always declines both). The spell is priced from the CASTING unit's
    /// eligible targets, since the already-chosen targets are not in the request (recorded
    /// approximation). Spends only while a token's buy beats its opportunity cost, capped per
    /// request so one cast never drains a whole pool - and (#442) never past the clamp a token can still move.
    /// </summary>
    public class TacticianCastAssistResolver : IStageResolver<CastAssistRequest, int>
    {
        private readonly ITableState _tableState;
        private readonly RuleEvaluator _evaluator;
        // #384: the game's see-through-allies setting, for the spell pricing's sight tests.
        private readonly bool _seeThroughFriendlyUnits;
        // #191 measurement switch (bench --old-bot): ignore what earlier assisters spent, as the shipped bot did.
        private readonly bool _legacy;

        public TacticianCastAssistResolver(ITableState tableState, RuleEvaluator evaluator,
            bool seeThroughFriendlyUnits = false, bool legacy = false)
        {
            _legacy = legacy;
            _tableState = tableState;
            _evaluator = evaluator;
            _seeThroughFriendlyUnits = seeThroughFriendlyUnits;
        }

        public Task<int> Resolve(CastAssistRequest request)
        {
            if (request.AvailableTokens <= 0) return Task.FromResult(0);

            ArmyData? army = SpellValuation.ArmyOf(_tableState, request.CastingUnit.GetValue().PlayerID);
            RuntimeSpell? spell = army == null ? null : SpellValuation.FindByName(army, request.SpellName);
            if (spell == null) return Task.FromResult(0); // unknown spell: decline, like solo

            float gross = SpellValuation.GrossCastValue(_evaluator, _tableState, request.CastingUnit, spell,
                _seeThroughFriendlyUnits);
            float perToken = gross / 6f;
            if (perToken <= TacticianWeights.CastTokenValue) return Task.FromResult(0);

            // #442 (#429): a token only buys a face while the roll is inside the engine's 2-6 clamp - past the 2+
            // floor (a boost) or the 6+ ceiling (a hinder) it buys nothing. #191: measured from the roll as it
            // stands when this unit is asked - the caster's passive bonus and granted tokens, plus the request's
            // PriorModifier (self-boost, relay, earlier assists) - so several helpers no longer each pay the whole
            // way to the floor. Not known here: enemy hindrance declared after the friendly helpers.
            IUnit caster = request.CastingUnit.GetValue();
            int raw = CastSpellStage.CastSuccessThreshold - CastRollRules.Net(caster, _evaluator, live: false)
                - GrantedRollModifiers.PeekNet(caster, ERollKind.Cast) - (_legacy ? 0 : request.PriorModifier);
            int cap = Math.Min(request.AvailableTokens, TacticianWeights.CastAssistMaxTokens);
            int useful;
            if (request.IsFriendly)
            {
                // Tokens that only climb back to the 6+ ceiling (a heavily hindered cast) buy nothing either.
                int dead = Math.Max(0, raw - DiceUtilities.MAXIMUM_SUCCESS_ROLL);
                if (cap <= dead) return Task.FromResult(0);
                useful = raw - DiceUtilities.MINIMUM_SUCCESS_ROLL;
            }
            else
            {
                // Friendly helpers may have pushed the roll past the 2+ floor: the first tokens only undo that.
                int dead = Math.Max(0, DiceUtilities.MINIMUM_SUCCESS_ROLL - raw);
                if (cap <= dead) return Task.FromResult(0);
                useful = DiceUtilities.MAXIMUM_SUCCESS_ROLL - raw;
            }
            if (useful <= 0) return Task.FromResult(0);

            return Task.FromResult(Math.Min(useful, cap));
        }
    }
}
