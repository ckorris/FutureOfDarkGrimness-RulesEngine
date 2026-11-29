using FDG.Data;
using FDG.Rules.Dispatch;
using FDG.Rules.Foundation;

namespace FDG.Ai.Tactician
{
    /// <summary>
    /// #442: rule definitions by name for the Tactician - the core catalog plus every army's embedded definitions,
    /// read from the persisted army rule data (<see cref="ArmyData.RestoreRuleData"/>), which is exactly what the
    /// game's own army-load resolver was built from (<c>GameBootstrap.BuildRuleResolver</c> /
    /// <c>RestoreArmyRuleData</c>). Built lazily, once: army rule data never changes mid-game.
    /// <para>
    /// Two readers. A policy that has to price a choice BEFORE it is granted asks "what does the rule named X do"
    /// (an activation pick's helper rule - <see cref="Resolvers.TacticianAbilityEffectResolver"/>). And since #474
    /// phase 3d it IS the resolver behind the Tactician's evaluator, which until then was bare: a rule a unit holds
    /// through a RuleGrant token (an aura's Regeneration, a spell's buff or debuff) was invisible to every estimate
    /// - the #191 gap. <see cref="RuleEvaluator"/> walks grants only when it has a resolver.
    /// </para>
    /// </summary>
    public sealed class TacticianRuleLookup : IRuleResolver
    {
        private readonly ITableState _tableState;
        private readonly object _gate = new();
        private volatile RuleResolver? _resolver;

        public TacticianRuleLookup(ITableState tableState)
        {
            _tableState = tableState;
        }

        public bool TryResolve(string ruleName, out ResolvedRule rule) => Resolver().TryResolve(ruleName, out rule);

        public ResolvedRule Resolve(string rule) => Resolver().Resolve(rule);

        public IEnumerable<Rules.Definitions.SpecialRuleDefinition> Definitions => Resolver().Definitions;

        // Built once, on first use (search workers share one lookup, hence the lock).
        private RuleResolver Resolver()
        {
            RuleResolver? resolver = _resolver;
            if (resolver != null) return resolver;
            lock (_gate)
            {
                return _resolver ??= Build(_tableState);
            }
        }

        private static RuleResolver Build(ITableState tableState)
        {
            RuleResolver resolver = CoreRuleCatalog.CreateResolver();
            foreach (IArmy army in tableState.Armies.Objects)
            {
                if (army is not ArmyData data) continue;
                Rules.Serialization.ArmyRuleDataPersistence.PersistedArmyRuleData? persisted = data.RestoreRuleData();
                if (persisted == null) continue;
                foreach (Rules.Definitions.SpecialRuleDefinition definition in persisted.RuleDefinitions)
                    resolver.RegisterOrReplace(definition);
            }
            return resolver;
        }
    }
}
