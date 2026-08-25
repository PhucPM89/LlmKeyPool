namespace LlmKeyPool.Selection;

/// <summary>
/// Everything a selector needs beyond the candidate list.
/// </summary>
/// <param name="Cursor">
/// A monotonically increasing counter, reserved by the pool *before* the request is issued.
/// </param>
/// <param name="Now">Current time, from the pool's <see cref="TimeProvider"/>.</param>
/// <param name="AffinityKey">Caller-supplied routing hint, from <see cref="RentOptions.AffinityKey"/>.</param>
public readonly record struct RentContext(long Cursor, DateTimeOffset Now, string? AffinityKey);

/// <summary>
/// Decides the order in which candidate keys are tried.
/// </summary>
/// <remarks>
/// A selector returns an <em>order</em>, not a single pick, because the first choice may be at its
/// concurrency limit. The pool walks the returned sequence until one key yields a slot.
/// </remarks>
public interface IKeySelector
{
    /// <summary>Orders <paramref name="candidates"/> by preference, most preferred first.</summary>
    IReadOnlyList<KeyEntry> Order(IReadOnlyList<KeyEntry> candidates, in RentContext context);
}
