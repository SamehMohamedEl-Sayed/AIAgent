namespace AgentSystem.Domain.Exceptions;

/// <summary>
/// Base for violations of a domain rule. These map onto HTTP 4xx responses in
/// the API's exception-handling middleware - see <c>ExceptionHandlingMiddleware</c>.
/// </summary>
public abstract class DomainException : Exception
{
    protected DomainException(string code, string message, Exception? inner = null)
        : base(message, inner)
        => Code = code;

    public string Code { get; }
}

/// <summary>An invariant was violated while constructing or mutating a value/entity.</summary>
public sealed class DomainValidationException : DomainException
{
    public DomainValidationException(string code, string message) : base(code, message)
    {
    }
}

/// <summary>A state machine rejected the requested transition.</summary>
public sealed class InvalidStateTransitionException : DomainException
{
    public InvalidStateTransitionException(string entity, string from, string to)
        : base("state.invalid_transition", $"{entity} cannot move from '{from}' to '{to}'.")
    {
        From = from;
        To = to;
    }

    public string From { get; }
    public string To { get; }
}

public sealed class EntityNotFoundException : DomainException
{
    public EntityNotFoundException(string entity, object id)
        : base("entity.not_found", $"{entity} '{id}' was not found.")
    {
    }
}

public sealed class BusinessRuleViolationException : DomainException
{
    public BusinessRuleViolationException(string code, string message) : base(code, message)
    {
    }
}

/// <summary>Raised when a caller lacks a permission required by a domain operation.</summary>
public sealed class PermissionDeniedException : DomainException
{
    public PermissionDeniedException(string permission)
        : base("permission.denied", $"The required permission '{permission}' is missing.")
        => Permission = permission;

    public string Permission { get; }
}
