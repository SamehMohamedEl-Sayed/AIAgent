using AgentSystem.SharedKernel.Results;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AgentSystem.API.Controllers;

/// <summary>
/// Shared controller base. It translates the <see cref="Result"/> envelope into
/// HTTP status codes in one place, so no controller repeats that mapping.
/// </summary>
[ApiController]
[Authorize]
[Produces("application/json")]
[Route("api/v{version:apiVersion}/[controller]")]
public abstract class ApiControllerBase : ControllerBase
{
    private ISender? _mediator;

    protected ISender Mediator => _mediator ??= HttpContext.RequestServices.GetRequiredService<ISender>();

    protected IActionResult FromResult(Result result)
        => result.IsSuccess ? NoContent() : Problem(result.Error);

    protected IActionResult FromResult<T>(Result<T> result)
        => result.IsSuccess ? Ok(result.Value) : Problem(result.Error);

    /// <summary>Returns 201 with a Location header when the result carries a new resource.</summary>
    protected IActionResult CreatedFromResult<T>(Result<T> result, string actionName, Func<T, object> routeValues)
        => result.IsSuccess
            ? CreatedAtAction(actionName, routeValues(result.Value), result.Value)
            : Problem(result.Error);

    /// <summary>
    /// Maps an <see cref="Error"/> onto the status code its
    /// <see cref="ErrorType"/> implies, and returns an RFC 7807 body.
    /// </summary>
    protected IActionResult Problem(Error error)
    {
        var status = error.Type switch
        {
            ErrorType.Validation => StatusCodes.Status400BadRequest,
            ErrorType.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorType.Forbidden => StatusCodes.Status403Forbidden,
            ErrorType.NotFound => StatusCodes.Status404NotFound,
            ErrorType.Conflict => StatusCodes.Status409Conflict,
            ErrorType.Unavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status400BadRequest
        };

        var problem = new ProblemDetails
        {
            Status = status,
            Title = error.Code,
            Detail = error.Message,
            Instance = HttpContext.Request.Path
        };

        problem.Extensions["code"] = error.Code;
        problem.Extensions["correlationId"] = HttpContext.Response.Headers[SharedKernel.Constants.HttpHeaders.CorrelationId].FirstOrDefault();

        return StatusCode(status, problem);
    }
}
