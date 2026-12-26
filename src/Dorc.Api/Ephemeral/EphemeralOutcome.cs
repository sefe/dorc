using Microsoft.AspNetCore.Mvc;

namespace Dorc.Api.Ephemeral
{
    public enum EphemeralOutcomeKind
    {
        Ok,
        BadRequest,
        Forbidden,
        NotFound,
        Conflict
    }

    public sealed record EphemeralOutcome<T>(
        EphemeralOutcomeKind Kind,
        T? Value = default,
        string? ErrorMessage = null)
    {
        public static EphemeralOutcome<T> Ok(T value) => new(EphemeralOutcomeKind.Ok, Value: value);

        public static EphemeralOutcome<T> BadRequest(string message) =>
            new(EphemeralOutcomeKind.BadRequest, ErrorMessage: message);

        public static EphemeralOutcome<T> Forbidden() => new(EphemeralOutcomeKind.Forbidden);

        public static EphemeralOutcome<T> NotFound(string message) =>
            new(EphemeralOutcomeKind.NotFound, ErrorMessage: message);

        public static EphemeralOutcome<T> Conflict(string message) =>
            new(EphemeralOutcomeKind.Conflict, ErrorMessage: message);

        public IActionResult ToActionResult(ControllerBase controller) => Kind switch
        {
            EphemeralOutcomeKind.Ok => controller.Ok(Value),
            EphemeralOutcomeKind.BadRequest => controller.BadRequest(ErrorMessage),
            EphemeralOutcomeKind.Forbidden => controller.Forbid(),
            EphemeralOutcomeKind.NotFound => controller.NotFound(ErrorMessage),
            EphemeralOutcomeKind.Conflict => controller.Conflict(ErrorMessage),
            _ => controller.StatusCode(500)
        };
    }
}
