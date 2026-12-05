// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using Xunit;

namespace Azure.Deployments.Extensibility.TypeGeneration.Tests.Support;

internal static class ManifestGraphAssert
{
    public static void Equivalent(TypeGenerationProjectContribution expected, TypeGenerationProjectContribution actual)
    {
        var forward = new Dictionary<TypeDefinition, TypeDefinition>(ReferenceEqualityComparer.Instance);
        var reverse = new Dictionary<TypeDefinition, TypeDefinition>(ReferenceEqualityComparer.Instance);
        var locationForward = new Dictionary<SourceLocation, SourceLocation>(ReferenceEqualityComparer.Instance);
        var locationReverse = new Dictionary<SourceLocation, SourceLocation>(ReferenceEqualityComparer.Instance);
        var fileForward = new Dictionary<TypeGenerationSourceFile, TypeGenerationSourceFile>(ReferenceEqualityComparer.Instance);
        var fileReverse = new Dictionary<TypeGenerationSourceFile, TypeGenerationSourceFile>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(TypeDefinition Expected, TypeDefinition Actual)>();
        Assert.Equal(expected.ResourceTypes.Length, actual.ResourceTypes.Length);
        for (var index = 0; index < expected.ResourceTypes.Length; index++)
        {
            var left = expected.ResourceTypes[index];
            var right = actual.ResourceTypes[index];
            Assert.Equal(left.Name, right.Name);
            Assert.Equal<string>(left.ApiVersions, right.ApiVersions);
            Assert.Equal(left.ReadableScopes, right.ReadableScopes);
            Assert.Equal(left.WritableScopes, right.WritableScopes);
            Location(left.SourceLocation, right.SourceLocation);
            Edge(left.Body, right.Body);
            Assert.Equal(left.ResourceFunctions.Length, right.ResourceFunctions.Length);
            for (var functionIndex = 0; functionIndex < left.ResourceFunctions.Length; functionIndex++)
            {
                var a = left.ResourceFunctions[functionIndex];
                var b = right.ResourceFunctions[functionIndex];
                Assert.Equal(a.Name, b.Name);
                Assert.Equal(a.Description, b.Description);
                Assert.Equal(a.Availability, b.Availability);
                Location(a.SourceLocation, b.SourceLocation);
                Edge(a.InputType, b.InputType);
                Edge(a.OutputType, b.OutputType);
            }
        }
        Assert.Equal(expected.ConfigurationCandidates.Length, actual.ConfigurationCandidates.Length);
        for (var index = 0; index < expected.ConfigurationCandidates.Length; index++)
        {
            var left = expected.ConfigurationCandidates[index];
            var right = actual.ConfigurationCandidates[index];
            Assert.Equal(left.DeclaringTypeName, right.DeclaringTypeName);
            Location(left.SourceLocation, right.SourceLocation);
            Edge(left.Schema, right.Schema);
            Assert.Equal(left.Diagnostics.Length, right.Diagnostics.Length);
            for (var diagnosticIndex = 0; diagnosticIndex < left.Diagnostics.Length; diagnosticIndex++)
            {
                var a = left.Diagnostics[diagnosticIndex];
                var b = right.Diagnostics[diagnosticIndex];
                Assert.Equal(a.Code, b.Code);
                Assert.Equal(a.Severity, b.Severity);
                Assert.Equal(a.Message, b.Message);
                Location(a.SourceLocation, b.SourceLocation);
                var aRelated = expected.SourceProvenance.GetRelatedLocations(a);
                var bRelated = actual.SourceProvenance.GetRelatedLocations(b);
                Assert.Equal(aRelated.Length, bRelated.Length);
                for (var relatedIndex = 0; relatedIndex < aRelated.Length; relatedIndex++) Location(aRelated[relatedIndex], bRelated[relatedIndex]);
            }
        }
        while (pending.TryPop(out var pair))
        {
            var left = pair.Expected;
            var right = pair.Actual;
            if (forward.TryGetValue(left, out var mapped))
            {
                Assert.Same(mapped, right);
                continue;
            }
            if (reverse.TryGetValue(right, out var original)) Assert.Same(original, left);
            forward.Add(left, right);
            reverse.Add(right, left);
            Assert.Equal(left.GetType(), right.GetType());
            Location(left.SourceLocation, right.SourceLocation);
            switch (left)
            {
                case AnyTypeDefinition or NullTypeDefinition or BooleanTypeDefinition: break;
                case IntegerTypeDefinition a:
                    var b = Assert.IsType<IntegerTypeDefinition>(right);
                    Assert.Equal(a.MinValue, b.MinValue);
                    Assert.Equal(a.MaxValue, b.MaxValue);
                    break;
                case StringTypeDefinition a:
                    var text = Assert.IsType<StringTypeDefinition>(right);
                    Assert.Equal(a.Sensitive, text.Sensitive);
                    Assert.Equal(a.MinLength, text.MinLength);
                    Assert.Equal(a.MaxLength, text.MaxLength);
                    Assert.Equal(a.Pattern, text.Pattern);
                    break;
                case StringLiteralTypeDefinition a:
                    Assert.Equal(a.Value, Assert.IsType<StringLiteralTypeDefinition>(right).Value);
                    break;
                case ArrayTypeDefinition a:
                    var array = Assert.IsType<ArrayTypeDefinition>(right);
                    Assert.Equal(a.MinLength, array.MinLength);
                    Assert.Equal(a.MaxLength, array.MaxLength);
                    Edge(a.ItemType, array.ItemType);
                    break;
                case ObjectTypeDefinition a:
                    var obj = Assert.IsType<ObjectTypeDefinition>(right);
                    Assert.Equal(a.Name, obj.Name);
                    Assert.Equal(a.Sensitive, obj.Sensitive);
                    Properties(a.Properties, obj.Properties);
                    Edge(a.AdditionalProperties, obj.AdditionalProperties);
                    break;
                case DiscriminatedObjectTypeDefinition a:
                    var discriminated = Assert.IsType<DiscriminatedObjectTypeDefinition>(right);
                    Assert.Equal(a.Name, discriminated.Name);
                    Assert.Equal(a.Discriminator, discriminated.Discriminator);
                    Properties(a.BaseProperties, discriminated.BaseProperties);
                    Assert.Equal(a.Cases.Keys.Order(StringComparer.Ordinal), discriminated.Cases.Keys.Order(StringComparer.Ordinal));
                    foreach (var key in a.Cases.Keys) Edge(a.Cases[key], discriminated.Cases[key]);
                    break;
                case UnionTypeDefinition a:
                    var union = Assert.IsType<UnionTypeDefinition>(right);
                    Assert.Equal(a.Elements.Length, union.Elements.Length);
                    for (var index = 0; index < a.Elements.Length; index++)
                    {
                        Assert.Equal(a.Elements[index].Availability, union.Elements[index].Availability);
                        Location(a.Elements[index].SourceLocation, union.Elements[index].SourceLocation);
                        Edge(a.Elements[index].Type, union.Elements[index].Type);
                    }
                    break;
                default: throw new InvalidOperationException("Unknown test graph type.");
            }
        }

        void Edge(TypeDefinition? left, TypeDefinition? right)
        {
            if (left is null) { Assert.Null(right); return; }
            Assert.NotNull(right);
            pending.Push((left, right));
        }
        void Properties(IReadOnlyList<PropertyDefinition> left, IReadOnlyList<PropertyDefinition> right)
        {
            Assert.Equal(left.Count, right.Count);
            for (var index = 0; index < left.Count; index++)
            {
                var a = left[index];
                var b = right[index];
                Assert.Equal(a.Name, b.Name);
                Assert.Equal(a.Flags, b.Flags);
                Assert.Equal(a.Description, b.Description);
                Assert.Equal(a.Versioning.Availability, b.Versioning.Availability);
                Assert.Equal(a.Versioning.NameChangedFrom, b.Versioning.NameChangedFrom);
                Assert.Equal(a.Versioning.RequiredChangedFrom, b.Versioning.RequiredChangedFrom);
                Assert.Equal(a.Versioning.TypeChangedFrom?.AtVersion, b.Versioning.TypeChangedFrom?.AtVersion);
                Edge(a.Versioning.TypeChangedFrom?.PreviousValue, b.Versioning.TypeChangedFrom?.PreviousValue);
                Edge(a.Type, b.Type);
                Location(a.SourceLocation, b.SourceLocation);
            }
        }
        void Location(SourceLocation? left, SourceLocation? right)
        {
            if (left is null) { Assert.Null(right); return; }
            Assert.NotNull(right);
            Assert.Equal(left, right);
            if (locationForward.TryGetValue(left, out var prior)) Assert.Same(prior, right);
            else locationForward.Add(left, right);
            if (locationReverse.TryGetValue(right, out var original)) Assert.Same(original, left);
            else locationReverse.Add(right, left);
            var a = expected.SourceProvenance.Locations[left];
            var b = actual.SourceProvenance.Locations[right];
            Assert.Equal(a.Physical, b.Physical);
            Assert.Equal(a.Mapped, b.Mapped);
            Assert.Equal(a.File.Path, b.File.Path);
            Assert.Equal(a.File.Checksum, b.File.Checksum);
            if (fileForward.TryGetValue(a.File, out var file)) Assert.Same(file, b.File);
            else fileForward.Add(a.File, b.File);
            if (fileReverse.TryGetValue(b.File, out var source)) Assert.Same(source, a.File);
            else fileReverse.Add(b.File, a.File);
        }
    }
}
