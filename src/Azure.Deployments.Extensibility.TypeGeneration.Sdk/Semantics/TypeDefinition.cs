// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Azure.Deployments.Extensibility.TypeGeneration.Semantics;
public abstract record TypeDefinition
{
    public SourceLocation? SourceLocation { get; init; }
}

public sealed record AnyTypeDefinition : TypeDefinition;
public sealed record NullTypeDefinition : TypeDefinition;
public sealed record BooleanTypeDefinition : TypeDefinition;
public sealed record IntegerTypeDefinition : TypeDefinition
{
    public long? MinValue { get; init; }
    public long? MaxValue { get; init; }
}

public sealed record StringTypeDefinition : TypeDefinition
{
    public bool Sensitive { get; init; }
    public long? MinLength { get; init; }
    public long? MaxLength { get; init; }
    public string? Pattern { get; init; }
}

public sealed record StringLiteralTypeDefinition : TypeDefinition
{
    public required string Value { get; init; }
}

public sealed record ArrayTypeDefinition : TypeDefinition
{
    private TypeDefinition itemType = null!;
    private bool graphPending;
    public required TypeDefinition ItemType { get => !graphPending ? itemType : throw new InvalidOperationException("The graph is not linked."); init => itemType = value; }
    public long? MinLength { get; init; }
    public long? MaxLength { get; init; }

    public ArrayTypeDefinition()
    {
    }

    [SetsRequiredMembers]
    internal ArrayTypeDefinition(bool graphConstruction)
    {
        if (!graphConstruction)
        {
            throw new ArgumentException("Use the public constructor for a complete node.", nameof(graphConstruction));
        }

        ItemType = null!;
        graphPending = true;
    }

    internal void CompleteGraph(TypeDefinition item)
    {
        if (!graphPending)
        {
            throw new InvalidOperationException("The graph node is already linked.");
        }

        itemType = item ?? throw new ArgumentNullException(nameof(item));
        graphPending = false;
    }

    // Graph initializers may reference the node, but must not inspect unfinished children
    // or publish the graph before its outermost constructor has returned.
    [SetsRequiredMembers]
    internal ArrayTypeDefinition(Func<ArrayTypeDefinition, TypeDefinition> initialize)
    {
        if (initialize is null)
        {
            throw new ArgumentNullException(nameof(initialize));
        }

        ItemType = initialize(this) ?? throw new ArgumentException("The initializer must return an item type.", nameof(initialize));
    }
}

public sealed record ObjectTypeDefinition : TypeDefinition
{
    private ImmutableArray<PropertyDefinition> properties;
    private TypeDefinition? additionalProperties;
    private bool graphPending;
    public required string Name { get; init; }
    public required ImmutableArray<PropertyDefinition> Properties { get => !graphPending ? properties : throw new InvalidOperationException("The graph is not linked."); init => properties = value; }
    public TypeDefinition? AdditionalProperties { get => !graphPending ? additionalProperties : throw new InvalidOperationException("The graph is not linked."); init => additionalProperties = value; }
    public bool Sensitive { get; init; }

    public ObjectTypeDefinition()
    {
    }

    [SetsRequiredMembers]
    internal ObjectTypeDefinition(string name)
    {
        Name = name;
        graphPending = true;
    }

    internal void CompleteGraph(ImmutableArray<PropertyDefinition> members, TypeDefinition? additional)
    {
        if (!graphPending)
        {
            throw new InvalidOperationException("The graph node is already linked.");
        }

        if (members.IsDefault)
        {
            throw new ArgumentException("Properties must be initialized.", nameof(members));
        }

        properties = members;
        additionalProperties = additional;
        graphPending = false;
    }

    [SetsRequiredMembers]
    internal ObjectTypeDefinition(string name, Func<ObjectTypeDefinition, (ImmutableArray<PropertyDefinition> Properties, TypeDefinition? AdditionalProperties)> initialize)
    {
        if (initialize is null)
        {
            throw new ArgumentNullException(nameof(initialize));
        }

        Name = name;
        var contents = initialize(this);
        if (contents.Properties.IsDefault)
        {
            throw new ArgumentException("The initializer must return an initialized property array.", nameof(initialize));
        }

        Properties = contents.Properties;
        AdditionalProperties = contents.AdditionalProperties;
    }
}

public sealed record DiscriminatedObjectTypeDefinition : TypeDefinition
{
    private ImmutableArray<PropertyDefinition> baseProperties;
    private ImmutableDictionary<string, ObjectTypeDefinition> cases = null!;
    private bool graphPending;
    public required string Name { get; init; }
    public required string Discriminator { get; init; }
    public required ImmutableArray<PropertyDefinition> BaseProperties { get => !graphPending ? baseProperties : throw new InvalidOperationException("The graph is not linked."); init => baseProperties = value; }
    public required ImmutableDictionary<string, ObjectTypeDefinition> Cases { get => !graphPending ? cases : throw new InvalidOperationException("The graph is not linked."); init => cases = value; }

    public DiscriminatedObjectTypeDefinition()
    {
    }

    [SetsRequiredMembers]
    internal DiscriminatedObjectTypeDefinition(string name, string discriminator)
    {
        Name = name;
        Discriminator = discriminator;
        Cases = ImmutableDictionary<string, ObjectTypeDefinition>.Empty;
        graphPending = true;
    }

    internal void CompleteGraph(ImmutableArray<PropertyDefinition> members, ImmutableDictionary<string, ObjectTypeDefinition> variants)
    {
        if (!graphPending)
        {
            throw new InvalidOperationException("The graph node is already linked.");
        }

        if (members.IsDefault)
        {
            throw new ArgumentException("Base properties must be initialized.", nameof(members));
        }

        baseProperties = members;
        cases = variants ?? throw new ArgumentNullException(nameof(variants));
        graphPending = false;
    }

    [SetsRequiredMembers]
    internal DiscriminatedObjectTypeDefinition(string name, string discriminator, Func<DiscriminatedObjectTypeDefinition, (ImmutableArray<PropertyDefinition> BaseProperties, ImmutableDictionary<string, ObjectTypeDefinition> Cases)> initialize)
    {
        if (initialize is null)
        {
            throw new ArgumentNullException(nameof(initialize));
        }

        Name = name;
        Discriminator = discriminator;
        var contents = initialize(this);
        if (contents.BaseProperties.IsDefault || contents.Cases is null)
        {
            throw new ArgumentException("The initializer must return initialized base properties and cases.", nameof(initialize));
        }

        BaseProperties = contents.BaseProperties;
        Cases = contents.Cases;
    }
}

public sealed record UnionTypeDefinition : TypeDefinition
{
    private ImmutableArray<UnionElementDefinition> elements;
    private bool graphPending;
    public required ImmutableArray<UnionElementDefinition> Elements { get => !graphPending ? elements : throw new InvalidOperationException("The graph is not linked."); init => elements = value; }

    public UnionTypeDefinition()
    {
    }

    [SetsRequiredMembers]
    internal UnionTypeDefinition(bool graphConstruction) => graphPending = graphConstruction ? true : throw new ArgumentException("Use the public constructor for a complete node.", nameof(graphConstruction));
    internal void CompleteGraph(ImmutableArray<UnionElementDefinition> members)
    {
        if (!graphPending)
        {
            throw new InvalidOperationException("The graph node is already linked.");
        }

        if (members.IsDefault)
        {
            throw new ArgumentException("Elements must be initialized.", nameof(members));
        }

        elements = members;
        graphPending = false;
    }

    [SetsRequiredMembers]
    internal UnionTypeDefinition(Func<UnionTypeDefinition, ImmutableArray<UnionElementDefinition>> initialize)
    {
        if (initialize is null)
        {
            throw new ArgumentNullException(nameof(initialize));
        }

        var elements = initialize(this);
        if (elements.IsDefault)
        {
            throw new ArgumentException("The initializer must return an initialized element array.", nameof(initialize));
        }

        Elements = elements;
    }
}

public sealed record UnionElementDefinition
{
    public required TypeDefinition Type { get; init; }
    public VersionAvailability Availability { get; init; } = new();
    public SourceLocation? SourceLocation { get; init; }
}
