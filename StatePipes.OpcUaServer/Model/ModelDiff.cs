namespace StatePipes.OpcUaServer.Model
{
    /// <summary>
    /// What changed between the model the server serves and a newly discovered one. Nodes match by path and DataTypes
    /// by full name; a matched one is replaced when what it is (kind, type, arguments, fields, enum values) differs.
    /// Unchanged nodes are left alone, so clients' subscriptions on them keep working across a redeploy.
    /// </summary>
    /// <param name="AddedNodes">In the new model's order: parents first.</param>
    /// <param name="RemovedNodes">Children first, so each can be deleted before its parent.</param>
    /// <param name="ReplacedNodes">In the new model's order, holding the new specs; includes every descendant of a replaced node.</param>
    internal sealed record ModelDiff(IReadOnlyList<NodeSpec> AddedNodes, IReadOnlyList<NodeSpec> RemovedNodes, IReadOnlyList<NodeSpec> ReplacedNodes,
        IReadOnlyList<string> AddedDataTypes, IReadOnlyList<string> RemovedDataTypes, IReadOnlyList<string> ReplacedDataTypes)
    {
        public bool IsEmpty => AddedNodes.Count == 0 && RemovedNodes.Count == 0 && ReplacedNodes.Count == 0
            && AddedDataTypes.Count == 0 && RemovedDataTypes.Count == 0 && ReplacedDataTypes.Count == 0;

        public static ModelDiff Between(AddressSpaceModel current, AddressSpaceModel next)
        {
            var currentNodes = current.Nodes.ToDictionary(n => n.Path);
            var nextPaths = next.Nodes.Select(n => n.Path).ToHashSet();
            var added = next.Nodes.Where(n => !currentNodes.ContainsKey(n.Path)).ToList();
            // Replacing a node deletes its descendants with it, so every kept descendant is replaced too (parents come first).
            HashSet<string> replacedPaths = [];
            var replaced = next.Nodes.Where(n => currentNodes.TryGetValue(n.Path, out var old)
                && (old.Signature != n.Signature || replacedPaths.Contains(n.ParentPath)) && replacedPaths.Add(n.Path)).ToList();
            var removed = current.Nodes.Where(n => !nextPaths.Contains(n.Path)).Reverse().ToList();

            var currentTypes = DataTypeSignatures(current);
            var nextTypes = DataTypeSignatures(next);
            var addedTypes = nextTypes.Keys.Where(t => !currentTypes.ContainsKey(t)).ToList();
            var removedTypes = currentTypes.Keys.Where(t => !nextTypes.ContainsKey(t)).ToList();
            var replacedTypes = nextTypes.Where(t => currentTypes.TryGetValue(t.Key, out var old) && old != t.Value).Select(t => t.Key).ToList();
            return new ModelDiff(added, removed, replaced, addedTypes, removedTypes, replacedTypes);
        }

        /// <summary>Enumerations then structures, each in its model's declaration order.</summary>
        private static Dictionary<string, string> DataTypeSignatures(AddressSpaceModel model)
        {
            Dictionary<string, string> signatures = [];
            foreach (var enumeration in model.Enumerations) signatures[enumeration.FullName] = "enum:" + enumeration.Signature;
            foreach (var structure in model.Structures) signatures[structure.FullName] = "struct:" + structure.Signature;
            return signatures;
        }
    }
}
