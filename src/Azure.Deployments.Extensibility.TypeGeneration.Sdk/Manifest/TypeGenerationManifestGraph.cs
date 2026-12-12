// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
using System.Collections.Immutable;
using Azure.Deployments.Extensibility.TypeGeneration.Diagnostics;
using Azure.Deployments.Extensibility.TypeGeneration.Semantics;
using static Azure.Deployments.Extensibility.TypeGeneration.Manifest.TypeGenerationManifestChecks;

namespace Azure.Deployments.Extensibility.TypeGeneration.Manifest;
internal sealed class TypeGenerationManifestGraph
{
    public Dictionary<TypeDefinition, int> TypeIds { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<SourceLocation, int> LocationIds { get; } = new(ReferenceEqualityComparer.Instance);
    public Dictionary<TypeGenerationSourceFile, int> FileIds { get; } = new(ReferenceEqualityComparer.Instance);
    public List<TypeDefinition> Types { get; } = [];
    public List<SourceLocation> Locations { get; } = [];
    public List<TypeGenerationSourceFile> Files { get; } = [];
    public ImmutableArray<ResourceTypeDefinition> Resources { get; }
    public ImmutableArray<TypeGenerationConfigurationCandidate> Configurations { get; }

    public TypeGenerationManifestGraph(TypeGenerationProjectContribution contribution, Action<TypeGenerationManifestStage> checkpoint)
    {
        Array(contribution.ResourceTypes, "/resources");
        Array(contribution.ConfigurationCandidates, "/configurationCandidates");
        Require(contribution.SourceProvenance is not null, "/sourceLocations", "Source provenance is required.");
        foreach (var resource in contribution.ResourceTypes)
        {
            Text(resource.Name, "/resources/name", nonempty: true);
            Array(resource.ApiVersions, "/resources/apiVersions");
        }

        Resources = contribution.ResourceTypes.OrderBy(resource => resource.Name, StringComparer.Ordinal).ThenBy(resource => resource.ApiVersions, VersionComparer.Instance).ToImmutableArray();
        Configurations = contribution.ConfigurationCandidates.OrderBy(candidate => candidate.DeclaringTypeName, StringComparer.Ordinal).ThenBy(candidate => candidate.SourceLocation?.FilePath, StringComparer.Ordinal).ThenBy(candidate => candidate.SourceLocation?.Start ?? -1).ThenBy(candidate => candidate.SourceLocation?.Length ?? -1).ToImmutableArray();
        var work = new Stack<(object Value, string Path)>();
        for (var index = Configurations.Length - 1; index >= 0; index--)
        {
            work.Push((Configurations[index], $"/configurationCandidates/{index}"));
        }

        for (var index = Resources.Length - 1; index >= 0; index--)
        {
            work.Push((Resources[index], $"/resources/{index}"));
        }

        while (work.TryPop(out var entry))
        {
            checkpoint(TypeGenerationManifestStage.Traverse);
            var path = entry.Path;
            switch (entry.Value)
            {
                case ResourceTypeDefinition resource:
                    Array(resource.ResourceFunctions, path + "/resourceFunctions");
                    PushArray(resource.ResourceFunctions, path + "/resourceFunctions");
                    Push(resource.Body, path + "/bodyTypeId");
                    Location(resource.SourceLocation, path + "/sourceLocationId");
                    break;
                case TypeGenerationConfigurationCandidate candidate:
                    Array(candidate.Diagnostics, path + "/diagnostics");
                    PushArray(candidate.Diagnostics, path + "/diagnostics");
                    if (candidate.Schema is not null)
                    {
                        Push(candidate.Schema, path + "/schemaTypeId");
                    }

                    Location(candidate.SourceLocation, path + "/sourceLocationId");
                    break;
                case ResourceFunctionDefinition function:
                    Push(function.OutputType, path + "/outputTypeId");
                    if (function.InputType is not null)
                    {
                        Push(function.InputType, path + "/inputTypeId");
                    }

                    Location(function.SourceLocation, path + "/sourceLocationId");
                    break;
                case PropertyDefinition property:
                    Require(property.Versioning is not null, path + "/versioning", "Property versioning is required.");
                    if (property.Versioning!.TypeChangedFrom is { } history)
                    {
                        Push(history.PreviousValue, path + "/versioning/typeChangedFrom/previousTypeId");
                    }

                    Push(property.Type, path + "/typeId");
                    Location(property.SourceLocation, path + "/sourceLocationId");
                    break;
                case UnionElementDefinition element:
                    Push(element.Type, path + "/typeId");
                    Location(element.SourceLocation, path + "/sourceLocationId");
                    break;
                case TypeGenDiagnostic diagnostic:
                    Location(diagnostic.SourceLocation, path + "/sourceLocationId");
                    var related = contribution.SourceProvenance.GetRelatedLocations(diagnostic);
                    Array(related, path + "/relatedSourceLocationIds");
                    for (var index = 0; index < related.Length; index++)
                    {
                        Location(related[index], $"{path}/relatedSourceLocationIds/{index}");
                    }

                    break;
                case TypeDefinition type:
                    if (TypeIds.ContainsKey(type))
                    {
                        break;
                    }

                    TypeIds.Add(type, checked(Types.Count + 1));
                    Types.Add(type);
                    path = $"/typeNodes/{Types.Count - 1}";
                    Location(type.SourceLocation, path + "/sourceLocationId");
                    switch (type)
                    {
                        case AnyTypeDefinition or NullTypeDefinition or BooleanTypeDefinition or IntegerTypeDefinition or StringTypeDefinition or StringLiteralTypeDefinition:
                            break;
                        case ArrayTypeDefinition array:
                            Push(array.ItemType, path + "/itemTypeId");
                            break;
                        case ObjectTypeDefinition obj:
                            Array(obj.Properties, path + "/properties");
                            if (obj.AdditionalProperties is not null)
                            {
                                Push(obj.AdditionalProperties, path + "/additionalPropertiesTypeId");
                            }

                            PushArray(obj.Properties, path + "/properties");
                            break;
                        case DiscriminatedObjectTypeDefinition obj:
                            Array(obj.BaseProperties, path + "/baseProperties");
                            Require(obj.Cases is not null, path + "/cases", "Cases must be initialized.");
                            var cases = obj.Cases!.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
                            for (var index = cases.Length - 1; index >= 0; index--)
                            {
                                Push(cases[index].Value, $"{path}/cases/{index}/typeId");
                            }

                            PushArray(obj.BaseProperties, path + "/baseProperties");
                            break;
                        case UnionTypeDefinition union:
                            Array(union.Elements, path + "/elements");
                            PushArray(union.Elements, path + "/elements");
                            break;
                        default:
                            throw new TypeGenerationManifestException(path + "/kind", "Unsupported semantic type implementation.");
                    }

                    break;
                default:
                    throw new InvalidOperationException("Unexpected graph traversal item.");
            }
        }

        void Push(object? value, string path)
        {
            Require(value is not null, path, "A required graph edge is null.");
            work.Push((value!, path));
        }

        void PushArray<T>(ImmutableArray<T> values, string path)
            where T : class
        {
            for (var index = values.Length - 1; index >= 0; index--)
            {
                Push(values[index], $"{path}/{index}");
            }
        }

        void Location(SourceLocation? location, string path)
        {
            if (location is null || LocationIds.ContainsKey(location))
            {
                return;
            }

            Require(contribution.SourceProvenance.Locations.TryGetValue(location, out var captured), path, "Source location has no reference-identity provenance.");
            Require(captured is not null && captured.File is not null, path, "Incomplete source document association.");
            var fileIndex = FileIds.TryGetValue(captured.File, out var existingFile) ? existingFile - 1 : Files.Count;
            TypeGenerationManifestValidator.Source(location, captured, $"/sourceLocations/{Locations.Count}", $"/sourceFiles/{fileIndex}");
            LocationIds.Add(location, checked(Locations.Count + 1));
            Locations.Add(location);
            if (!FileIds.ContainsKey(captured!.File))
            {
                FileIds.Add(captured.File, checked(Files.Count + 1));
                Files.Add(captured.File);
            }
        }
    }

    internal static IEnumerable<TypeDefinition> Edges(TypeDefinition node)
    {
        IEnumerable<PropertyDefinition> properties = node switch
        {
            ObjectTypeDefinition obj => obj.Properties,
            DiscriminatedObjectTypeDefinition obj => obj.BaseProperties,
            _ => [],
        };
        foreach (var property in properties)
        {
            yield return property.Type;
            if (property.Versioning.TypeChangedFrom is { } historical)
            {
                yield return historical.PreviousValue;
            }
        }

        if (node is ArrayTypeDefinition array)
        {
            yield return array.ItemType;
        }

        if (node is ObjectTypeDefinition { AdditionalProperties: { } additional })
        {
            yield return additional;
        }

        if (node is DiscriminatedObjectTypeDefinition discriminated)
        {
            foreach (var value in discriminated.Cases.Values)
            {
                yield return value;
            }
        }

        if (node is UnionTypeDefinition union)
        {
            foreach (var element in union.Elements)
            {
                yield return element.Type;
            }
        }
    }

    private sealed class VersionComparer : IComparer<ImmutableArray<string>>
    {
        public static VersionComparer Instance { get; } = new();

        public int Compare(ImmutableArray<string> left, ImmutableArray<string> right)
        {
            for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
            {
                var result = StringComparer.Ordinal.Compare(left[index], right[index]);
                if (result != 0)
                {
                    return result;
                }
            }

            return left.Length.CompareTo(right.Length);
        }
    }
}
