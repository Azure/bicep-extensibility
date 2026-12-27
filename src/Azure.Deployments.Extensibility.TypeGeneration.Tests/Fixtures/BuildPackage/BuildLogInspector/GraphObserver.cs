// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.Json;
using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Microsoft.Build.Framework;

public sealed class GraphObserver : Microsoft.Build.Utilities.Task
{
    public string Stage { get; set; } = "";
    public string ProjectPath { get; set; } = "";
    public string Framework { get; set; } = "";
    public ITaskItem[] Items { get; set; } = [];
    public ITaskItem[] Packages { get; set; } = [];
    public ITaskItem[] FileWrites { get; set; } = [];

    public override bool Execute()
    {
        var globals = ((IBuildEngine6)BuildEngine).GetGlobalProperties();
        Log.LogMessage(MessageImportance.High, "TGGRAPH|" + JsonSerializer.Serialize(new
        {
            Stage, Project = ProjectPath, Framework,
            Variant = TypeGenerationManifestCodec.BuildVariantKey(globals, default),
            Globals = globals.Where(pair => VisibleGlobals.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
            Items = Items.Select(Describe).ToArray(),
            Packages = Packages.Select(item => item.ItemSpec).ToArray(),
            FileWrites = FileWrites.Select(item => item.ItemSpec).ToArray(),
        }));
        return true;
    }

    internal static object Describe(ITaskItem item) => new
    {
        item.ItemSpec,
        Metadata = Fields.ToDictionary(name => name, item.GetMetadata, StringComparer.Ordinal),
    };

    private static readonly string[] VisibleGlobals =
    [
        "Configuration", "Platform", "TargetFramework", "RuntimeIdentifier", "SchemaFlavor", "EdgeTag", "EmptyProbe",
        "RemoveMe", "DropMe", "RemoveCommon", "OutputPath", "OutDir", "BuildProjectReferences", "BuildingInsideVisualStudio", "LeafLane",
    ];

    private static readonly string[] Fields =
    [
        "ProjectPath", "TargetFramework", "Configuration", "Platform", "RuntimeIdentifier", "BuildVariantKey",
        "ProtocolVersion", "ProducerVersion", "AssemblyName", "AssemblyIdentity", "CarrierPath", "ImplementationAssemblyPath",
        "ProducerContextPath", "PendingMarkerPath", "ManifestContentHash", "AssemblyMvid",
        "BicepTypeGenerationDirectReferenceId", "BicepTypeGenerationEffectiveRemoveProperties",
        "SetConfiguration", "SetPlatform", "SetTargetFramework", "Properties", "AdditionalProperties", "UndefineProperties",
        "GlobalPropertiesToRemove", "BuildReference", "ReferenceOutputAssembly", "Targets", "ToolsVersion",
        "IntermediateDirectory", "GeneratedSourceDirectory", "GeneratePackage", "PackagePath",
    ];
}
