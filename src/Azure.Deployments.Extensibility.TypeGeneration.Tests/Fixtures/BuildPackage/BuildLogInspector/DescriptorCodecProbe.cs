// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Deployments.Extensibility.TypeGeneration.Manifest;
using Bicep.TypeGeneration.MSBuild.Artifacts;
using Microsoft.Build.Utilities;

internal static class DescriptorCodecProbe
{
    public static void Run(string root)
    {
        foreach (var spelling in new[] { "ordinary", "semicolon;path", "literal%3Bpath" })
        {
            var directory = Path.Combine(root, spelling);
            var descriptor = new ManifestArtifactDescriptor(
                new(Path.Combine(directory, "Project.csproj"), "net10.0", "Release", "AnyCPU", null, "sha256:" + new string('0', 64)),
                1, "1.0.0", "Sample", "Sample, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
                Path.Combine(directory, "Carrier.g.cs"), Path.Combine(directory, "Sample.dll"), Path.Combine(directory, "producer-context.json"),
                Path.Combine(directory, "compilation.pending"), "sha256:" + new string('a', 64), Guid.Parse("12345678-abcd-4567-abcd-123456789abc"));
            var item = ManifestArtifactDescriptorItemCodec.Encode(descriptor);
            item.SetMetadata("MSBuildSourceProjectFile", Path.Combine(root, "Forwarder.csproj"));
            item.RemoveMetadata("RuntimeIdentifier");
            if (!ManifestArtifactSetValidator.Equivalent(descriptor, ManifestArtifactDescriptorItemCodec.Decode(item, "1.0.0")))
            {
                throw new InvalidOperationException("Descriptor values or escaping were not preserved.");
            }
            foreach (var field in new[] { "ItemSpec", "ProjectPath", "ProducerVersion", "ProtocolVersion", "CarrierPath", "BuildVariantKey", "AssemblyMvid", "TargetFramework" })
            {
                var invalid = new TaskItem(item);
                switch (field)
                {
                    case "ItemSpec": invalid.ItemSpec = Path.Combine(directory, "Other.g.cs"); break;
                    case "ProjectPath": invalid.RemoveMetadata(field); break;
                    case "ProducerVersion": invalid.SetMetadata(field, "2.0.0"); break;
                    case "ProtocolVersion": invalid.SetMetadata(field, "01"); break;
                    case "CarrierPath": invalid.SetMetadata(field, "relative.g.cs"); break;
                    case "BuildVariantKey": invalid.SetMetadata(field, "SHA256:" + new string('a', 64)); break;
                    case "AssemblyMvid": invalid.SetMetadata(field, descriptor.AssemblyMvid.ToString("D").ToUpperInvariant()); break;
                    case "TargetFramework": invalid.SetMetadata(field, "net9.0"); break;
                }
                Exception? failure = null;
                try { _ = ManifestArtifactDescriptorItemCodec.Decode(invalid, "1.0.0"); }
                catch (Exception error) when (error is ContributionArtifactException or Bicep.TypeGeneration.MSBuild.Production.BuildConfigurationException or TypeGenerationManifestException) { failure = error; }
                if (failure is null) { throw new InvalidOperationException("Invalid descriptor was accepted: " + field); }
            }
        }
    }
}
