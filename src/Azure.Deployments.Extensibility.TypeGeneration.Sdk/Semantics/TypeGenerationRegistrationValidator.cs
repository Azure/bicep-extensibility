// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;

namespace Azure.Deployments.Extensibility.TypeGeneration.Semantics;

internal static class TypeGenerationRegistrationValidator
{
    internal sealed record Conflict<T>(string Message, ImmutableArray<T> Registrations) where T : class;

    public static void Validate<T>(
        IEnumerable<T> registrations,
        Func<T, string> name,
        Func<T, ImmutableArray<string>> versions,
        Action<T, string, IEnumerable<T>> report,
        CancellationToken cancellationToken) where T : class
    {
        foreach (var conflict in FindConflicts(registrations, name, versions, cancellationToken))
        {
            foreach (var registration in conflict.Registrations)
            {
                report(registration, conflict.Message, conflict.Registrations);
            }
        }
    }

    public static IEnumerable<Conflict<T>> FindConflicts<T>(IEnumerable<T> registrations,
        Func<T, string> name, Func<T, ImmutableArray<string>> versions, CancellationToken cancellationToken) where T : class
    {
        foreach (var group in registrations.GroupBy(name, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var unversioned = group.Where(resource => versions(resource).IsEmpty).ToArray();
            if (unversioned.Length > 0 && unversioned.Length != group.Count())
            {
                yield return new($"Resource '{group.Key}' mixes versioned and unversioned definitions.", group.ToImmutableArray());
            }
            else if (unversioned.Length > 1)
            {
                yield return new($"Unversioned resource '{group.Key}' is registered more than once.", unversioned.ToImmutableArray());
            }

            foreach (var overlap in group.SelectMany(resource => versions(resource)
                .Where(version => !string.IsNullOrWhiteSpace(version)).Distinct(StringComparer.Ordinal)
                .Select(version => (Resource: resource, Version: version)))
                .GroupBy(item => item.Version, StringComparer.Ordinal).Where(items => items.Count() > 1).OrderBy(items => items.Key, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new($"Resource '{group.Key}' API version '{overlap.Key}' is registered more than once.",
                    overlap.Select(item => item.Resource).ToImmutableArray());
            }
        }
    }
}
