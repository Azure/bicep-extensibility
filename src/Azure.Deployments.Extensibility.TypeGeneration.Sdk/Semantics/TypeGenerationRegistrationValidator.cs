// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;

namespace Azure.Deployments.Extensibility.TypeGeneration.Semantics;

internal static class TypeGenerationRegistrationValidator
{
    public static void Validate<T>(
        IEnumerable<T> registrations,
        Func<T, string> name,
        Func<T, ImmutableArray<string>> versions,
        Action<T, string, IEnumerable<T>> report,
        CancellationToken cancellationToken) where T : class
    {
        foreach (var group in registrations.GroupBy(name, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var unversioned = group.Where(resource => versions(resource).IsEmpty).ToArray();
            if (unversioned.Length > 0 && unversioned.Length != group.Count())
            {
                foreach (var resource in group)
                {
                    report(resource, $"Resource '{group.Key}' mixes versioned and unversioned definitions.", group);
                }
            }

            if (unversioned.Length > 1)
            {
                foreach (var resource in unversioned)
                {
                    report(resource, $"Unversioned resource '{group.Key}' is registered more than once.", unversioned);
                }
            }

            foreach (var overlap in group.SelectMany(resource => versions(resource)
                .Where(version => !string.IsNullOrWhiteSpace(version)).Distinct(StringComparer.Ordinal)
                .Select(version => (Resource: resource, Version: version)))
                .GroupBy(item => item.Version, StringComparer.Ordinal).Where(items => items.Count() > 1))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var item in overlap)
                {
                    report(item.Resource, $"Resource '{group.Key}' API version '{overlap.Key}' is registered more than once.", overlap.Select(other => other.Resource));
                }
            }
        }
    }
}
