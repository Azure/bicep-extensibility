// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Microsoft.Build.Evaluation;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Bicep.TypeGeneration.MSBuild.Production;

internal static class LiteralTaskItem
{
    public static TaskItem Create(string itemSpec, IEnumerable<KeyValuePair<string, string>> metadata)
    {
        var item = new TaskItem(ProjectCollection.Escape(itemSpec));
        foreach (var pair in metadata) { ((ITaskItem2)item).SetMetadataValueLiteral(pair.Key, pair.Value); }
        return item;
    }

    public static TaskItem WithMetadata(ITaskItem original, IEnumerable<KeyValuePair<string, string>> metadata)
    {
        var item = new TaskItem(original);
        foreach (var pair in metadata) { ((ITaskItem2)item).SetMetadataValueLiteral(pair.Key, pair.Value); }
        return item;
    }
}
