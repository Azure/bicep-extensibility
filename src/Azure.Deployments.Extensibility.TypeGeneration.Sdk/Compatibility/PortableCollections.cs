// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
#if NETSTANDARD2_0
using System.Runtime.CompilerServices;

namespace Azure.Deployments.Extensibility.TypeGeneration;
internal sealed class ReferenceEqualityComparer : IEqualityComparer<object>
{
    public static ReferenceEqualityComparer Instance { get; } = new();

    public new bool Equals(object? first, object? second) => ReferenceEquals(first, second);
    public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
}

internal static class PortableCollections
{
    public static bool TryPop<T>(this Stack<T> stack, out T value)
    {
        if (stack.Count > 0)
        {
            value = stack.Pop();
            return true;
        }

        value = default!;
        return false;
    }

    public static bool TryDequeue<T>(this Queue<T> queue, out T value)
    {
        if (queue.Count > 0)
        {
            value = queue.Dequeue();
            return true;
        }

        value = default!;
        return false;
    }

    public static bool TryAdd<TKey, TValue>(this IDictionary<TKey, TValue> dictionary, TKey key, TValue value)
    {
        if (dictionary.ContainsKey(key))
        {
            return false;
        }

        dictionary.Add(key, value);
        return true;
    }
}
#endif
