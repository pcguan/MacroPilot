using System;
using System.Collections.Generic;

namespace MacroPilot.Services;

/// <summary>Bounded FIFO with normal-first eviction. Caller provides synchronization.</summary>
internal sealed class PriorityLogBuffer<T>
{
    private readonly record struct Entry(T Value, long Sequence, long Id, int Characters);
    private readonly LinkedList<Entry> _normal = new(), _important = new();
    private readonly Dictionary<long, LinkedListNode<Entry>>? _byId;
    private readonly Stack<LinkedListNode<Entry>> _pool = new();
    private readonly Func<T, RunLogRecord> _record;
    private readonly Action<T> _drop;
    private readonly int _capacity, _characterCapacity;
    private long _sequence;
    public int Count { get; private set; }
    public int Characters { get; private set; }

    internal PriorityLogBuffer(int capacity, int characterCapacity, Func<T, RunLogRecord> record,
        Action<T> drop, bool coalesce = false)
    {
        _capacity = capacity; _characterCapacity = characterCapacity; _record = record; _drop = drop;
        if (coalesce) _byId = new();
    }
    internal void Enqueue(T item)
    {
        var record = _record(item);
        int characters = record.CharacterCount;
        bool important = record.IsImportant;
        LinkedListNode<Entry>? reusable = null;
        if (_byId != null && _byId.TryGetValue(record.Id, out var previous))
        { Remove(previous, false, recycle: false); reusable = previous; }
        if (characters > _characterCapacity) { Recycle(reusable); _drop(item); return; }
        while (Count >= _capacity || Characters > _characterCapacity - characters)
        {
            var evict = _normal.First ?? (important ? _important.First : null);
            if (evict == null) { Recycle(reusable); _drop(item); return; } // Ordinary traffic must not erase the final error.
            if (reusable == null) { Remove(evict, true, recycle: false); reusable = evict; }
            else Remove(evict, true);
        }
        var node = reusable ?? (_pool.TryPop(out var reused) ? reused : new LinkedListNode<Entry>(default));
        node.Value = new(item, ++_sequence, record.Id, characters);
        (important ? _important : _normal).AddLast(node);
        if (_byId != null) _byId[record.Id] = node;
        Characters += characters; Count++;
    }
    private LinkedListNode<Entry>? First => _normal.First == null ? _important.First :
        _important.First == null ? _normal.First :
        _normal.First.Value.Sequence < _important.First.Value.Sequence ? _normal.First : _important.First;
    public bool TryPeek(out T item)
    {
        if (First is { } first) { item = first.Value.Value; return true; }
        item = default!; return false;
    }
    public T Dequeue() => First is { } first ? Remove(first, false) : throw new InvalidOperationException("Queue is empty.");
    public void TrimTo(int count)
    {
        while (Count > count) Remove((_normal.First ?? _important.First)!, true);
    }
    public void Clear()
    {
        while (First is { } node) Remove(node, false);
    }
    private void Recycle(LinkedListNode<Entry>? node)
    {
        if (node == null) return;
        node.Value = default; // Pooled nodes must not retain discarded text or directories.
        if (_pool.Count < 128) _pool.Push(node);
    }
    private T Remove(LinkedListNode<Entry> node, bool dropped, bool recycle = true)
    {
        var entry = node.Value;
        T item = entry.Value;
        node.List!.Remove(node); _byId?.Remove(entry.Id); Characters -= entry.Characters; Count--;
        if (recycle) Recycle(node);
        if (dropped) _drop(item);
        return item;
    }
}
