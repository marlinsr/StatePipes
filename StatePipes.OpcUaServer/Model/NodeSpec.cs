namespace StatePipes.OpcUaServer.Model
{
    internal enum NodeSpecKind { Object, Variable, Method }

    /// <summary>
    /// One node the server creates for the service: an event's object, one of its variables, or a command's method.
    /// <paramref name="Path"/> is the NodeId string and never changes for the same type and field.
    /// </summary>
    /// <param name="JsonPath">For an event field variable, its path inside the event JSON ("Speed.Value"); null otherwise.</param>
    /// <param name="MessageTypeFullName">The event or command type the node belongs to.</param>
    internal sealed record NodeSpec(string Path, string ParentPath, string BrowseName, NodeSpecKind Kind, MappedType? Type,
        IReadOnlyList<FieldModel> Arguments, string? JsonPath, string MessageTypeFullName)
    {
        /// <summary>A text form of what the node is, for deciding whether a rediscovered node must be replaced.</summary>
        public string Signature => $"{Kind}|{Type?.Signature}|{string.Join(",", Arguments.Select(a => a.Signature))}";
    }
}
