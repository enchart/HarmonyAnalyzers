using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace HarmonyAnalyzer.Generator;

internal readonly struct EquatableArray<T> : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    public static readonly EquatableArray<T> Empty = new(ImmutableArray<T>.Empty);

    private readonly ImmutableArray<T> _array;

    public EquatableArray(ImmutableArray<T> array)
    {
        _array = array;
    }

    public int Length => _array.IsDefault ? 0 : _array.Length;

    public bool IsEmpty => Length == 0;

    public T this[int index] => _array[index];

    public bool Equals(EquatableArray<T> other)
    {
        var leftLen = Length;
        var rightLen = other.Length;
        if (leftLen != rightLen)
            return false;

        for (var i = 0; i < leftLen; i++)
            if (!_array[i].Equals(other._array[i]))
                return false;

        return true;
    }

    public override bool Equals(object? obj)
    {
        return obj is EquatableArray<T> other && Equals(other);
    }

    public override int GetHashCode()
    {
        var len = Length;
        if (len == 0)
            return 0;

        unchecked
        {
            var hash = 17;
            for (var i = 0; i < len; i++)
                hash = hash * 31 + _array[i].GetHashCode();

            return hash;
        }
    }

    public IEnumerator<T> GetEnumerator()
    {
        if (_array.IsDefault)
            yield break;

        for (var i = 0; i < _array.Length; i++)
            yield return _array[i];
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    public static bool operator ==(EquatableArray<T> left, EquatableArray<T> right)
    {
        return left.Equals(right);
    }

    public static bool operator !=(EquatableArray<T> left, EquatableArray<T> right)
    {
        return !left.Equals(right);
    }
}