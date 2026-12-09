using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace HSMServer.Model.ManagementApi
{
    // The `error` codes of the uniform error contract (see ManagementApiErrorDto) and
    // the factory of its controller-side results. The codes are the machine-facing API
    // of the area — agents switch on them — so they map 1:1 onto HTTP status codes and
    // are append-only: a code is never renamed or reused for another status.
    public static class ManagementApiErrors
    {
        // 400 — request-shape or validation failure; details carries field-keyed messages.
        public const string ValidationFailedCode = "validation_failed";

        // 401 — missing or invalid bearer credential.
        public const string UnauthorizedCode = "unauthorized";

        // 403 — authenticated, but the token's grants do not cover the operation.
        public const string ForbiddenCode = "forbidden";

        // 404 — unknown, invisible or out-of-reach resource.
        public const string NotFoundCode = "not_found";

        // 409 — the write conflicts with server-side state.
        public const string ConflictCode = "conflict";

        // 422 — the request is well-formed and bound, but its content contradicts
        // server-side state (a condition property the target sensor's type does not
        // support, a chat that is not available on the node, an unresolvable
        // schedule reference). Introduced with the alert-administration surface
        // (#1500); details carries field-keyed messages like a 400. Append-only:
        // pre-#1500 endpoints keep answering 400 for their validation failures.
        public const string UnprocessableEntityCode = "unprocessable_entity";

        // 413 — the request body is larger than the action takes, refused before it is
        // bound (BoundedBodyAttribute, #2043); the message names the limit.
        public const string PayloadTooLargeCode = "payload_too_large";

        // 500 — unhandled server error; details carries {traceId}.
        public const string InternalErrorCode = "internal_error";

        // 503 — the server cannot evaluate this request within its resource
        // bounds right now; the message names the caller-side remedy (narrow the
        // request or simplify the pattern). NOT a validation failure: a 400
        // tells an agent its request is malformed, and a capacity abort is not.
        public const string ServiceUnavailableCode = "service_unavailable";


        // The single 404 message of the area: area-guard rejections (no such route,
        // wrong port, non-conforming endpoint), unknown ids and the authorization
        // evaluator's invisible-folder decision all render the SAME body — nothing
        // about resource existence or reachability may leak from it.
        public const string NotFoundMessage = "The requested resource was not found.";

        // The 403 body of every caller-wide read gate (schedules since #1393,
        // chats since the chat read surface): the owner is neither an admin nor
        // currently holding a role on any product/folder, so the whole surface is
        // out of reach. Single-sourced for the same reason as NotFoundMessage —
        // the list and the item answers of one surface must stay the same string.
        public const string NoBoundarySightMessage = "The token's owner cannot see any product or folder.";


        public static ObjectResult NotFound() =>
            new(new ManagementApiErrorDto { Error = NotFoundCode, Message = NotFoundMessage })
            {
                StatusCode = StatusCodes.Status404NotFound,
            };

        // A 404 that names what is missing. Only for a part of a resource the caller already sees and may change (a row of
        // a product an administrator administers, #2118), never for an unknown or invisible id: those keep the single body.
        public static ObjectResult NotFound(string message) =>
            new(new ManagementApiErrorDto { Error = NotFoundCode, Message = message ?? NotFoundMessage })
            {
                StatusCode = StatusCodes.Status404NotFound,
            };

        public static ObjectResult Forbidden(string message) =>
            new(new ManagementApiErrorDto { Error = ForbiddenCode, Message = message })
            {
                StatusCode = StatusCodes.Status403Forbidden,
            };

        public static ObjectResult Conflict(string message) =>
            new(new ManagementApiErrorDto { Error = ConflictCode, Message = message })
            {
                StatusCode = StatusCodes.Status409Conflict,
            };

        // 409 whose resolution needs a server-side resource reference: details
        // carries a resource pointer map (e.g. {"templateId": "<id>"} when the
        // create-path partial-apply conflict leaves a persisted template the
        // caller must PUT to fix — a re-POST would trip name uniqueness).
        // The pointers are the typed Dictionary<string, string> the write results
        // carry (PolicyWriteFailure.Details) — narrowing the parameter from object
        // keeps a caller from stuffing anything else into the published schema.
        public static ObjectResult Conflict(string message, Dictionary<string, string> details) =>
            new(new ManagementApiErrorDto
            {
                Error = ConflictCode,
                Message = message,
                Details = details is null ? null : details.ToDictionary(pair => pair.Key, pair => (object)pair.Value),
            })
            {
                StatusCode = StatusCodes.Status409Conflict,
            };

        // 422 with field-keyed details; an empty error map is not a validation
        // failure. The semantic-validation twin of Validation (400): same body
        // shape, different status — binding/shape problems are 400, contradictions
        // against server-side state are 422.
        public static ObjectResult UnprocessableEntity(IDictionary<string, string[]> errors) =>
            new(new ManagementApiErrorDto
            {
                Error = UnprocessableEntityCode,
                Message = "The request contradicts the current state of the resource.",
                Details = ToDetailsMap(errors),
            })
            {
                StatusCode = StatusCodes.Status422UnprocessableEntity,
            };

        public static ObjectResult PayloadTooLarge(string message) =>
            new(new ManagementApiErrorDto { Error = PayloadTooLargeCode, Message = message })
            {
                StatusCode = StatusCodes.Status413PayloadTooLarge,
            };

        public static ObjectResult Unavailable(string message) =>
            new(new ManagementApiErrorDto { Error = ServiceUnavailableCode, Message = message })
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable,
            };

        // Renders the management read services' failure (the area's shared
        // read envelope) through the uniform contract — the REST half of the
        // transport split; the MCP tools translate the same failure into tool
        // error text instead.
        public static IActionResult FromReadFailure(ManagementReadFailure failure) =>
            failure.Outcome switch
            {
                ManagementReadOutcome.Forbidden => Forbidden(failure.Message),
                ManagementReadOutcome.ValidationFailed => Validation(failure.Errors),
                ManagementReadOutcome.Unavailable => Unavailable(failure.Message),
                _ => NotFound(),
            };

        // 400 with field-keyed details; an empty error map is not a validation failure.
        public static ObjectResult Validation(IDictionary<string, string[]> errors) =>
            new(new ManagementApiErrorDto
            {
                Error = ValidationFailedCode,
                Message = "The request is invalid.",
                Details = ToDetailsMap(errors),
            })
            {
                StatusCode = StatusCodes.Status400BadRequest,
            };

        // The [ApiController] automatic-400 route into the contract for MANAGEMENT
        // actions: binding failures — malformed JSON, wrong types — bypass the action
        // body, so they cannot go through the controllers' Validation calls.
        public static IActionResult BindingFailureResponse(ActionContext context) =>
            Validation(FromModelState(context.ModelState));

        // The composition wired in Program.cs as InvalidModelStateResponseFactory:
        // management actions get the uniform contract, everything else goes to the
        // CAPTURED framework default verbatim — the sensor-data and Grafana APIs keep
        // their exact previous wire shape (problem+json content types, type, traceId),
        // not a reimplementation of it.
        // The default is guarded AT CAPTURE TIME (fail fast at startup wiring): a null
        // here would otherwise NRE per non-management binding failure, turning every
        // sensor-data 400 into a 500.
        public static Func<ActionContext, IActionResult> WrapBindingFailureFactory(
            Func<ActionContext, IActionResult> frameworkDefault)
        {
            ArgumentNullException.ThrowIfNull(frameworkDefault);

            return context => IsManagementAction(context)
                ? BindingFailureResponse(context)
                : frameworkDefault(context);
        }

        // The area-membership check of the binding-failure factory: the controller
        // carries [ManagementApi] — the same marker the area guard admits endpoints
        // by. inherit: true — endpoint metadata (what the guard reads) includes
        // attributes inherited from a base controller, and this check must not
        // silently diverge from it.
        public static bool IsManagementAction(ActionContext context) =>
            context.ActionDescriptor is ControllerActionDescriptor action &&
            action.ControllerTypeInfo.IsDefined(typeof(ManagementApiAttribute), inherit: true);

        // ModelState -> the contract's field-keyed details map. Keys stay exactly what
        // MVC produced (property paths, $.path[0] JSON paths) so a client can locate
        // the offending entry, same as with the controllers' manual validation. An
        // empty error message (a binder exception that is not a Format/
        // Overflow/InputFormatter one) gets the framework's own fallback wording —
        // a field key with an empty message is not actionable.
        public static IDictionary<string, string[]> FromModelState(ModelStateDictionary modelState) =>
            modelState
                .Where(entry => entry.Value.Errors.Count > 0)
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value.Errors
                        .Select(error => string.IsNullOrEmpty(error.ErrorMessage)
                            ? "The input was not valid."
                            : error.ErrorMessage)
                        .ToArray());

        // Field-keyed messages -> the DTO's typed details map (#1371): the values
        // (string arrays) serialize by runtime type exactly as they did when Details
        // was declared object, so the wire JSON is unchanged; an empty error map is
        // not a validation failure and answers an explicit null.
        private static Dictionary<string, object> ToDetailsMap(IDictionary<string, string[]> errors) =>
            errors is { Count: > 0 }
                ? errors.ToDictionary(pair => pair.Key, pair => (object)pair.Value)
                : null;
    }
}
