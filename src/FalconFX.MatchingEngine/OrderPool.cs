using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FalconFX.MatchingEngine.Models;

namespace FalconFX.MatchingEngine;

/// <summary>
///     Fixed-capacity node pool. Never-used slots are handed out by a bump index and returned
///     slots through an intrusive free list, so construction and <see cref="Reset" /> are O(1) and
///     pages of unused capacity are never touched (they cost address space, not physical memory).
/// </summary>
public sealed class OrderPool
{
    private const int ReturnedSentinel = int.MinValue;
    private readonly OrderNode[] _memory;
    private int _freeHead;
    private int _nextUnused;

    public OrderPool(int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(size, 0);
        _memory = new OrderNode[size];
        Reset();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Rent()
    {
        var index = _freeHead;
        if (index == -1)
        {
            if (_nextUnused == _memory.Length) return -1;
            index = _nextUnused++;
        }
        else
        {
            _freeHead = Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_memory), index).Next;
        }

        ref var node = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_memory), index);
        node.Next = -1;
        node.Prev = -1;
        return index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Return(int index)
    {
        Debug.Assert((uint)index < (uint)_nextUnused, "OrderPool.Return index out of bounds.");
        ref var node = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_memory), index);
        Debug.Assert(node.Prev != ReturnedSentinel, "Double-free detected in OrderPool.Return.");

        node.Prev = ReturnedSentinel;
        node.Next = _freeHead;
        _freeHead = index;
    }

    public void Reset()
    {
        _freeHead = -1;
        _nextUnused = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref OrderNode Get(int index)
    {
        Debug.Assert((uint)index < (uint)_memory.Length, "OrderPool.Get index out of bounds.");
        return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_memory), index);
    }
}
