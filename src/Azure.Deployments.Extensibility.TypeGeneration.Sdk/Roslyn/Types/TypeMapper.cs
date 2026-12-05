// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Roslyn.Properties;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Microsoft.CodeAnalysis;

namespace Azure.Deployments.Extensibility.TypeGeneration.Roslyn.Types;
internal sealed class TypeMapper(Compilation compilation, AuthoringSymbols symbols, ImmutableArray<TypeGenDiagnostic>.Builder diagnostics, CancellationToken cancellationToken, TypeGenerationSourceCapture? sources = null)
{
    private const int MaximumDepth = 128;
    private readonly Dictionary<ITypeSymbol, TypePlan> plans = new(SymbolEqualityComparer.IncludeNullability);
    private readonly Dictionary<(TypePlan Plan, bool Secure), TypeDefinition> nodes = [];
    private readonly INamedTypeSymbol enumerable = compilation.GetSpecialType(SpecialType.System_Collections_Generic_IEnumerable_T);
    private readonly INamedTypeSymbol? dictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.IDictionary`2");
    private readonly INamedTypeSymbol? readOnlyDictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.IReadOnlyDictionary`2");
    private readonly INamedTypeSymbol? nonGenericEnumerable = compilation.GetTypeByMetadataName("System.Collections.IEnumerable");
    public TypePlan ValidateRoot(INamedTypeSymbol schema, SourceLocation? location, string? rootName = null, bool configuration = false)
    {
        rootName ??= schema.ToDisplayString();
        var context = new DiagnosticContext($"{(configuration ? "Configuration" : "Resource")} '{rootName}'", rootName, location, null, sources?.BaseReference(schema), true);
        var emitted = new List<TypeGenDiagnostic>();
        if (schema.TypeKind != TypeKind.Class || schema.IsStatic || ContainsTypeParameter(schema))
        {
            Report(new(TypeGenDiagnosticCodes.UnsupportedSchema, TypeGenDiagnosticSeverity.Error, $"Root schema '{schema.ToDisplayString()}' must be a non-static class without open type parameters.", location), context, emitted);
            return new(schema, location, schema.Name);
        }

        var plan = GetPlan(schema.WithNullableAnnotation(NullableAnnotation.NotAnnotated), location, schema.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), 0);
        if (plan.Kind != Shape.Object)
        {
            Report(new(TypeGenDiagnosticCodes.UnsupportedSchema, TypeGenDiagnosticSeverity.Error, $"Root schema '{schema.ToDisplayString()}' must be an object class or record, not a collection or scalar.", location), context, emitted);
        }

        ReportPlan(plan, schema.WithNullableAnnotation(NullableAnnotation.NotAnnotated), context, ReportingPlans(plan), new HashSet<TypePlan>(), emitted);
        return plan;
    }

    public TypeDefinition Build(TypePlan plan) => Build(plan, false);
    public TypeMapper Fork(ImmutableArray<TypeGenDiagnostic>.Builder candidateDiagnostics)
    {
        // Only fork after successful validation/materialization; failed candidates never replace this cache.
        var fork = new TypeMapper(compilation, symbols, candidateDiagnostics, cancellationToken, sources);
        foreach (var pair in plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fork.plans.Add(pair.Key, pair.Value);
        }

        foreach (var pair in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            fork.nodes.Add(pair.Key, pair.Value);
        }

        return fork;
    }

    private TypePlan GetPlan(ITypeSymbol type, SourceLocation? location, string path, int depth)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.None)
        {
            type = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }

        if (plans.TryGetValue(type, out var existing))
        {
            return existing;
        }

        var plan = new TypePlan(type, location, path);
        if (depth >= MaximumDepth)
        {
            Fail(plan, TypeGenDiagnosticCodes.TypeGraphTooDeep, $"The type graph exceeds {MaximumDepth} nested shapes, possibly due to an expanding generic recursion.", location);
            return plan;
        }

        // Register before following edges: a repeated active symbol is a graph edge, not another traversal.
        plans.Add(type, plan);
        if (type is INamedTypeSymbol nullable && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            plan.Kind = Shape.Nullable;
            plan.ItemSymbol = nullable.TypeArguments[0];
            plan.Item = GetPlan(plan.ItemSymbol, location, path + ".value", depth + 1);
            return plan;
        }

        if (type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated)
        {
            plan.Kind = Shape.Nullable;
            plan.ItemSymbol = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            plan.Item = GetPlan(plan.ItemSymbol, location, path, depth + 1);
            return plan;
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                plan.Kind = Shape.String;
                return plan;
            case SpecialType.System_Boolean:
                plan.Kind = Shape.Boolean;
                return plan;
            case SpecialType.System_SByte:
                return Integer(plan, sbyte.MinValue, sbyte.MaxValue);
            case SpecialType.System_Byte:
                return Integer(plan, byte.MinValue, byte.MaxValue);
            case SpecialType.System_Int16:
                return Integer(plan, short.MinValue, short.MaxValue);
            case SpecialType.System_UInt16:
                return Integer(plan, ushort.MinValue, ushort.MaxValue);
            case SpecialType.System_Int32:
                return Integer(plan, int.MinValue, int.MaxValue);
            case SpecialType.System_UInt32:
                return Integer(plan, uint.MinValue, uint.MaxValue);
            case SpecialType.System_Int64:
                return Integer(plan, long.MinValue, long.MaxValue);
            case SpecialType.System_UInt64:
                Fail(plan, TypeGenDiagnosticCodes.UnsupportedIntegerRange, "The ulong range cannot be represented by the ETSM signed long bounds.", location);
                return plan;
        }

        if (type is IArrayTypeSymbol array)
        {
            if (array.Rank != 1 || !array.IsSZArray)
            {
                Fail(plan, TypeGenDiagnosticCodes.UnsupportedType, "Only single-dimensional vector arrays are supported.", location);
                return plan;
            }

            plan.Kind = Shape.Array;
            plan.ItemSymbol = array.ElementType;
            plan.Item = GetPlan(plan.ItemSymbol, location, path + "[]", depth + 1);
            return plan;
        }

        if (type is not INamedTypeSymbol named || named.IsUnboundGenericType || ContainsTypeParameter(named))
        {
            Unsupported(plan, location);
            return plan;
        }

        if (named.TypeKind == TypeKind.Enum)
        {
            plan.Kind = Shape.Enum;
            plan.EnumMembers = named.GetMembers().OfType<IFieldSymbol>().Where(field => field.HasConstantValue).OrderBy(field => EnumOrder(field.ConstantValue!)).ToImmutableArray();
            if (plan.EnumMembers.IsEmpty)
            {
                Fail(plan, TypeGenDiagnosticCodes.UnsupportedType, $"Enum '{named.ToDisplayString()}' has no named values to export.", location);
            }

            return plan;
        }

        var candidates = named.AllInterfaces.Prepend(named).ToArray();
        var maps = candidates.Where(candidate => SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, dictionary) || SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, readOnlyDictionary)).ToArray();
        if (maps.Length > 0)
        {
            if (maps.Any(map => map.TypeArguments[0].SpecialType != SpecialType.System_String))
            {
                Fail(plan, TypeGenDiagnosticCodes.InvalidDictionaryKey, "Dictionary keys must be strings.", location);
                return plan;
            }

            var values = maps.Select(map => map.TypeArguments[1]).Distinct<ITypeSymbol>(SymbolEqualityComparer.IncludeNullability).ToArray();
            if (values.Length != 1)
            {
                Fail(plan, TypeGenDiagnosticCodes.AmbiguousCollection, "Dictionary interfaces expose different value types.", location);
                return plan;
            }

            plan.Kind = Shape.Map;
            plan.ItemSymbol = values[0];
            plan.Item = GetPlan(plan.ItemSymbol, location, path + ".value", depth + 1);
            return plan;
        }

        var elements = candidates.Where(candidate => SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, enumerable)).Select(candidate => candidate.TypeArguments[0]).Distinct<ITypeSymbol>(SymbolEqualityComparer.IncludeNullability).ToArray();
        if (elements.Length > 0)
        {
            if (elements.Length != 1)
            {
                Fail(plan, TypeGenDiagnosticCodes.AmbiguousCollection, "Collection interfaces expose different element types.", location);
                return plan;
            }

            plan.Kind = Shape.Array;
            plan.ItemSymbol = elements[0];
            plan.Item = GetPlan(plan.ItemSymbol, location, path + "[]", depth + 1);
            return plan;
        }

        if (candidates.Any(candidate => SymbolEqualityComparer.Default.Equals(candidate, nonGenericEnumerable)) || named.TypeKind != TypeKind.Class || named.IsStatic || named.SpecialType != SpecialType.None)
        {
            Unsupported(plan, location);
            return plan;
        }

        plan.Kind = Shape.Object;
        var propertyDiagnostics = ImmutableArray.CreateBuilder<TypeGenDiagnostic>();
        var properties = EffectivePropertyCollector.Collect(named, symbols, propertyDiagnostics, cancellationToken, sources, (diagnostic, member) => plan.PropertyDiagnostics.Add((diagnostic, member)));
        plan.Properties = properties.Select(property => (property, GetPlan(property.Symbol.Type, property.SourceLocation, path + "." + property.Name, depth + 1))).ToImmutableArray();
        return plan;
    }

    private TypeDefinition Build(TypePlan plan, bool secure)
    {
        cancellationToken.ThrowIfCancellationRequested();
        secure &= plan.Kind is Shape.String or Shape.Array or Shape.Nullable;
        var key = (plan, secure);
        if (nodes.TryGetValue(key, out var existing))
        {
            return existing;
        }

        TypeDefinition node = plan.Kind switch
        {
            Shape.String => new StringTypeDefinition
            {
                Sensitive = secure,
                SourceLocation = plan.Location
            },
            Shape.Boolean => new BooleanTypeDefinition
            {
                SourceLocation = plan.Location
            },
            Shape.Integer => new IntegerTypeDefinition
            {
                MinValue = plan.MinValue,
                MaxValue = plan.MaxValue,
                SourceLocation = plan.Location,
            },
            Shape.Nullable => new UnionTypeDefinition(current =>
            {
                nodes.Add(key, current);
                return[new()
                {
                    Type = Build(plan.Item!, secure),
                    SourceLocation = plan.Location
                }, new()
                {
                    Type = new NullTypeDefinition
                    {
                        SourceLocation = plan.Location
                    },
                    SourceLocation = plan.Location
                }, ];
            })
            {
                SourceLocation = plan.Location
            },
            Shape.Array => new ArrayTypeDefinition(current =>
            {
                nodes.Add(key, current);
                return Build(plan.Item!, secure);
            })
            {
                SourceLocation = plan.Location
            },
            Shape.Map => new ObjectTypeDefinition($"Map:{plan.Path}", current =>
            {
                nodes.Add(key, current);
                return ([], Build(plan.Item!, false));
            })
            {
                SourceLocation = plan.Location
            },
            Shape.Object => new ObjectTypeDefinition(plan.Symbol.Name, current =>
            {
                nodes.Add(key, current);
                return (plan.Properties.Select(property => new PropertyDefinition { Name = property.Property.Name, Type = Build(property.Plan, property.Property.IsSecure), Description = property.Property.Description, Flags = property.Property.Flags, SourceLocation = property.Property.SourceLocation, }).ToImmutableArray(), null);
            })
            {
                SourceLocation = SourceLocationConverter.FromSymbol(plan.Symbol, sources)
            },
            Shape.Enum => new UnionTypeDefinition
            {
                Elements = plan.EnumMembers.Select(member => new UnionElementDefinition { Type = new StringLiteralTypeDefinition { Value = member.Name, SourceLocation = SourceLocationConverter.FromSymbol(member, sources) }, SourceLocation = SourceLocationConverter.FromSymbol(member, sources), }).ToImmutableArray(),
                SourceLocation = SourceLocationConverter.FromSymbol(plan.Symbol, sources),
            },
            _ => throw new InvalidOperationException("An invalid type plan cannot be materialized. Validate all roots before building."),
        };
        nodes[key] = node;
        return node;
    }

    private static TypePlan Integer(TypePlan plan, long min, long max)
    {
        plan.Kind = Shape.Integer;
        plan.MinValue = min;
        plan.MaxValue = max;
        return plan;
    }

    private static bool ContainsTypeParameter(ITypeSymbol type) => type is ITypeParameterSymbol || type is IArrayTypeSymbol array && ContainsTypeParameter(array.ElementType) || type is INamedTypeSymbol named && (named.TypeArguments.Any(ContainsTypeParameter) || named.ContainingType is { } containing && ContainsTypeParameter(containing));
    private static ulong EnumOrder(object value) => value switch
    {
        sbyte number => unchecked((ulong)number),
        short number => unchecked((ulong)number),
        int number => unchecked((ulong)number),
        long number => unchecked((ulong)number),
        _ => Convert.ToUInt64(value, System.Globalization.CultureInfo.InvariantCulture),
    };
    private void Unsupported(TypePlan plan, SourceLocation? location) => Fail(plan, TypeGenDiagnosticCodes.UnsupportedType, $"Unsupported schema type '{plan.Symbol.ToDisplayString()}'.", location);
    private void Fail(TypePlan plan, string code, string message, SourceLocation? location)
    {
        plan.Errors = [new(code, TypeGenDiagnosticSeverity.Error, message, null)];
    }

    private HashSet<TypePlan> ReportingPlans(TypePlan root)
    {
        var parents = new Dictionary<TypePlan, List<TypePlan>>();
        var visited = new HashSet<TypePlan>();
        var reporting = new HashSet<TypePlan>();
        var pending = new Stack<TypePlan>();
        pending.Push(root);
        while (pending.TryPop(out var plan))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(plan))
            {
                continue;
            }

            if (!plan.Errors.IsEmpty || plan.PropertyDiagnostics.Count > 0)
            {
                reporting.Add(plan);
            }

            foreach (var(property, child)in plan.Properties)
            {
                AddEdge(plan, child, property.Symbol.Type);
            }

            if (plan.Item is { } item && plan.ItemSymbol is { } symbol)
            {
                AddEdge(plan, item, symbol);
            }
        }

        var changed = new Queue<TypePlan>(reporting);
        while (changed.TryDequeue(out var plan))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!parents.TryGetValue(plan, out var ancestors))
            {
                continue;
            }

            foreach (var parent in ancestors)
            {
                if (reporting.Add(parent))
                {
                    changed.Enqueue(parent);
                }
            }
        }

        return reporting;
        void AddEdge(TypePlan parent, TypePlan child, ITypeSymbol occurrence)
        {
            if (!parents.TryGetValue(child, out var ancestors))
            {
                parents.Add(child, ancestors = []);
            }

            ancestors.Add(parent);
            if (IsOblivious(occurrence))
            {
                reporting.Add(parent);
            }

            pending.Push(child);
        }
    }

    private static bool IsOblivious(ITypeSymbol type) => type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.None;
    private void ReportPlan(TypePlan plan, ITypeSymbol occurrence, DiagnosticContext context, HashSet<TypePlan> reporting, HashSet<TypePlan> active, List<TypeGenDiagnostic> emitted)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsOblivious(occurrence))
        {
            Report(new(TypeGenDiagnosticCodes.ObliviousNullability, TypeGenDiagnosticSeverity.Warning, $"Type '{occurrence.ToDisplayString()}' has no nullable annotation. Its legacy non-null shape is preserved; enable nullable annotations to specify nullability.", null), context, emitted);
        }

        // Shared valid subgraphs must not be expanded once per possible path through a DAG.
        if (!reporting.Contains(plan) || !active.Add(plan))
        {
            return;
        }

        foreach (var error in plan.Errors)
        {
            Report(error, context, emitted);
        }

        foreach (var(diagnostic, member)in plan.PropertyDiagnostics)
        {
            var child = member is null ? context : PropertyContext(context, member);
            Report(diagnostic, child, emitted);
        }

        if (plan.Item is { } item && plan.ItemSymbol is { } itemSymbol)
        {
            var suffix = plan.Kind == Shape.Array ? "[]" : plan.Kind == Shape.Map ? "[*]" : "";
            ReportPlan(item, itemSymbol, context with { Path = context.Path + suffix, IsRoot = false }, reporting, active, emitted);
        }

        foreach (var(property, child)in plan.Properties)
        {
            ReportPlan(child, property.Symbol.Type, PropertyContext(context, property.Symbol), reporting, active, emitted);
        }

        active.Remove(plan);
    }

    private DiagnosticContext PropertyContext(DiagnosticContext parent, IPropertySymbol property)
    {
        var local = IsLocal(property) ? sources?.PropertyType(property) ?? SourceLocationConverter.FromSymbol(property, sources) : null;
        var anchor = local ?? (parent.IsRoot ? parent.BaseAnchor : null) ?? parent.Anchor;
        var name = EffectivePropertyCollector.PublicName(property);
        var segment = name.Any(character => !char.IsLetterOrDigit(character) && character != '_') ? "[" + System.Text.Json.JsonSerializer.Serialize(name) + "]" : "." + name;
        return parent with
        {
            Path = parent.Path + segment,
            Anchor = anchor,
            Member = property,
            IsRoot = false
        };
    }

    private void Report(TypeGenDiagnostic template, DiagnosticContext context, List<TypeGenDiagnostic> emitted)
    {
        var message = $"{context.Owner}. Property path: {context.Path}. {template.Message}";
        SourceLocation? externalDeclaration = null;
        if (context.Member is { } member && !IsLocal(member))
        {
            message += $" Related member: {member.ToDisplayString()}. Declaring assembly: {member.ContainingAssembly.Identity.Name}.";
            externalDeclaration = SourceLocationConverter.FromSymbol(member, sources);
        }

        var primary = template.SourceLocation is { } original && (sources is null || sources.IsLocal(original)) ? original : context.Anchor;
        var diagnostic = new TypeGenDiagnostic(template.Code, template.Severity, message, primary);
        if (!emitted.Any(previous => previous.Code == diagnostic.Code && previous.Message == diagnostic.Message && ReferenceEquals(previous.SourceLocation, diagnostic.SourceLocation)))
        {
            emitted.Add(diagnostic);
            diagnostics.Add(diagnostic);
            if (sources is not null)
            {
                sources.SetRelated(diagnostic, sources.GetRelated(template).Cast<SourceLocation?>().Append(template.SourceLocation).Append(externalDeclaration));
            }
        }
    }

    private bool IsLocal(ISymbol symbol) => symbol.Locations.Any(location => location.IsInSource && location.SourceTree is { } tree && compilation.ContainsSyntaxTree(tree));
    private sealed record DiagnosticContext(string Owner, string Path, SourceLocation? Anchor, IPropertySymbol? Member, SourceLocation? BaseAnchor, bool IsRoot);
    internal enum Shape
    {
        Unsupported,
        String,
        Boolean,
        Integer,
        Nullable,
        Array,
        Map,
        Enum,
        Object
    }

    internal sealed class TypePlan(ITypeSymbol symbol, SourceLocation? location, string path)
    {
        public ITypeSymbol Symbol { get; } = symbol;
        public SourceLocation? Location { get; } = location;
        public string Path { get; } = path;
        public Shape Kind { get; set; }
        public long? MinValue { get; set; }
        public long? MaxValue { get; set; }
        public TypePlan? Item { get; set; }
        public ITypeSymbol? ItemSymbol { get; set; }
        public ImmutableArray<(EffectiveProperty Property, TypePlan Plan)> Properties { get; set; } = [];
        public ImmutableArray<IFieldSymbol> EnumMembers { get; set; } = [];
        public ImmutableArray<TypeGenDiagnostic> Errors { get; set; } = [];
        public List<(TypeGenDiagnostic Diagnostic, IPropertySymbol? Member)> PropertyDiagnostics { get; } = [];
    }
}
