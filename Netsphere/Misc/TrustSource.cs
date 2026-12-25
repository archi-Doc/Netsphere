// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Netsphere;

/// <summary>
/// Tracks recent observations and selects a value when its trust threshold is met.
/// </summary>
/// <typeparam name="T">The observed value type.</typeparam>
[TinyhandObject]
public sealed partial class TrustSource<T>
{
    /// <summary>
    /// The number of recent observations that the parameterless constructor keeps.
    /// </summary>
    public const int DefaultCapacity = 32;

    /// <summary>
    /// The trust threshold that the parameterless constructor uses.
    /// </summary>
    public const int DefaultTrustMinimum = 4;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrustSource{T}"/> class. It is empty.
    /// </summary>
    /// <param name="capacity">The number of recent observations to keep.</param>
    /// <param name="trustMinimum">The number of observations required to fix a value.</param>
    public TrustSource(int capacity, int trustMinimum)
    {
        Debug.Assert(capacity > 0);
        Debug.Assert(trustMinimum > 0);
        Debug.Assert(capacity >= trustMinimum);

        this.Capacity = capacity;
        this.TrustMinimum = trustMinimum;
        this.counterPool = new(() => new(), this.Capacity);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TrustSource{T}"/> class. It uses <see cref="DefaultCapacity"/> and <see cref="DefaultTrustMinimum"/>.
    /// </summary>
    public TrustSource()
        : this(DefaultCapacity, DefaultTrustMinimum)
    {// Deserialization creates the instance here. The capacity and the threshold are not serialized.
    }

    [TinyhandObject]
    [ValueLinkObject]
    private partial class Item
    {
        [Link(Primary = true, Type = ChainType.QueueList, Name = "Queue")]
        public Item()
        {
            this.Value = default!;
        }

        [Key(0)]
        public T Value { get; set; }

        // [Key(1)]
        // public long AddedMics { get; set; }

        public override string ToString()
            => $"Item {this.Value?.ToString()}";
    }

    [TinyhandObject]
    [ValueLinkObject]
    private partial class Counter
    {
        public Counter()
        {
            this.Value = default!;
        }

        [Key(0)]
        [Link(Primary = true, Type = ChainType.Unordered, GenerateValue = false)]
        public T Value { get; set; }

        [Key(1)]
        [Link(Type = ChainType.Ordered, GenerateValue = true)]
        public long Count { get; set; }

        public override string ToString()
            => $"{this.Count} x {this.Value?.ToString()}";
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the number of recent observations to keep. It is not serialized.
    /// </summary>
    [IgnoreMember]
    public int Capacity { get; private set; }

    /// <summary>
    /// Gets the number of observations required to fix a value. It is not serialized.
    /// </summary>
    [IgnoreMember]
    public int TrustMinimum { get; private set; }

    /// <summary>
    /// Gets the number of observations.
    /// </summary>
    public int Count => this.items.Count;

    /// <summary>
    /// Gets a value indicating whether a value is fixed, that is, trusted.
    /// </summary>
    public bool IsFixed => this.isFixed;

    /// <summary>
    /// Gets a value indicating whether there are enough observations, but they do not agree on a value.
    /// </summary>
    public bool IsInconsistent => !this.isFixed && this.IsAboveMinimum;

    /// <summary>
    /// Gets a value indicating whether the observation count has reached the trust threshold.
    /// </summary>
    public bool IsAboveMinimum => this.items.Count >= this.TrustMinimum;

    // public T? FixedOrDefault => this.fixedValue;

    private readonly Lock lockObject = new();
    // private readonly ObjectPool<Item> itemPool;
    private readonly ObjectPool<Counter> counterPool;

    [Key(0)]
    private Item.GoshujinClass items = new(); // using (this.lockObject.EnterScope())

    [Key(1)]
    private Counter.GoshujinClass counters = new(); // using (this.lockObject.EnterScope())

    [Key(2)]
    private bool isFixed;

    [Key(3)]
    private T? fixedValue;

    #endregion

    /// <summary>
    /// Adds an observation. The oldest observation is discarded when the capacity is reached. If another value becomes trusted, the collection is cleared.
    /// The trusted value is no longer trusted when its last observation has been discarded.
    /// </summary>
    /// <param name="value">The observed value.</param>
    public void Add(T value)
    {
        using (this.lockObject.EnterScope())
        {
            Counter? counter;
            if (this.counters.ValueChain.TryGetValue(value, out counter))
            {// Increment counter
                counter.CountValue++;
            }
            else
            {// New counter
                counter = this.counterPool.Rent();
                counter.Value = value;
                counter.Count = 1;
                counter.Goshujin = this.counters;
            }

            Item item;
            if (this.items.Count >= this.Capacity &&
                this.items.QueueChain.TryPeek(out var oldest))
            {// Reuse the oldest item. Detach it from the owner; Dequeue() alone leaves the owner reference, so re-adding below would be a no-op.
                item = oldest;
                item.Goshujin = null;
                if (this.counters.ValueChain.TryGetValue(item.Value, out var counter2))
                {
                    counter2.CountValue--;
                    if (counter2.CountValue == 0)
                    {// Return counter
                        counter2.Goshujin = null;
                        this.counterPool.Return(counter2);
                    }
                }
            }
            else
            {
                item = new();
            }

            item.Value = value;
            item.Goshujin = this.items;

            if (this.isFixed)
            {// Fixed
                if (this.fixedValue is null)
                {
                    if (value is null)
                    {// Identical
                        return;
                    }
                }
                else if (this.fixedValue.Equals(value))
                {// Identical
                    return;
                }

                if (this.counters.CountChain.Last is { } last)
                {
                    if (last.Value is null)
                    {
                        if (this.fixedValue is not null && this.CanFix(last))
                        {// Fix -> Unfix
                            this.ClearInternal();
                        }
                    }
                    else if (!last.Value.Equals(this.fixedValue) && this.CanFix(last))
                    {// Fix -> Unfix
                        this.ClearInternal();
                    }
                }

                if (this.isFixed && !this.counters.ValueChain.TryGetValue(this.fixedValue!, out _))
                {// No observation of the fixed value is left in the window: it is no longer trusted. The observations are kept, so the source is inconsistent until one value has half of them.
                    this.isFixed = false;
                    this.fixedValue = default;
                }
            }
            else
            {// Not fixed
                var last = this.counters.CountChain.Last;
                if (last is not null && this.CanFix(last))
                {// Fix
                 // this.ClearInternal(false);
                    this.isFixed = true;
                    this.fixedValue = last.Value;
                }
            }
        }
    }

    /// <summary>
    /// Gets the trusted value.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> if a value is fixed.</returns>
    public bool TryGetFixed([MaybeNullWhen(false)] out T value)
    {// isFixed and fixedValue change together under the lock; reading them without it can pair a fixed state with a default value.
        using (this.lockObject.EnterScope())
        {
            value = this.fixedValue;
            return this.isFixed && value is not null;
        }
    }

    /// <summary>
    /// Gets the trusted value, or the most frequent value if none is trusted yet.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <param name="isFixed"><see langword="true"/> if the value is trusted.</param>
    /// <returns><see langword="true"/> if there is a value.</returns>
    public bool TryGet([MaybeNullWhen(false)] out T value, out bool isFixed)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.isFixed)
            {// Fixed
                isFixed = true;
                value = this.fixedValue;
                return value is not null;
            }

            isFixed = false;
            var last = this.counters.CountChain.Last;
            if (last is not null)
            {// Use the value with the highest count as the provisional value.
                value = last.Value;
                return value is not null;
            }
            else
            {// No value
                value = default;
                return false;
            }
        }
    }

    /// <summary>
    /// Removes all observations and the trusted value.
    /// </summary>
    public void Clear()
    {
        using (this.lockObject.EnterScope())
        {
            this.ClearInternal();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ClearInternal()
    {
        this.items.ClearAll();
        this.counters.ClearAll();
        this.isFixed = false;
        this.fixedValue = default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanFix(Counter counter)
    {
        return counter.Count >= this.TrustMinimum &&
            counter.Count >= (this.items.Count >> 1);
    }
}
