namespace LogisticsTenderDemo.Core;

/// <summary>
/// Base type for failures that are safe to show to the user. Anything else is a bug or an
/// infrastructure problem and must only be shown as a generic message.
/// </summary>
public abstract class DomainException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A business rule rejected the input or the state transition (HTTP 422).</summary>
public sealed class RuleViolationException(string message) : DomainException(message);

/// <summary>Someone else changed the data first (HTTP 409).</summary>
public sealed class ConflictException(string message, Exception? inner = null) : DomainException(message, inner);

/// <summary>The item does not exist, or the caller may not know that it exists (HTTP 404).</summary>
public sealed class NotFoundException(string message) : DomainException(message);

/// <summary>The caller is known but not allowed to do this (HTTP 403).</summary>
public sealed class ForbiddenException(string message) : DomainException(message);

/// <summary>An external system could not be reached. The message says what was saved and how to continue.</summary>
public sealed class ProviderUnavailableException(string message, Exception inner) : DomainException(message, inner);
