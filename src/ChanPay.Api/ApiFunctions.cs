using System.Globalization;
using System.Numerics;
using System.Text.Json;
using ChanPay.Application;
using ChanPay.Cards;
using ChanPay.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace ChanPay.Api;

public sealed class ApiFunctions(
    SessionService sessions,
    EventCreationService eventCreation,
    EventQueryService eventQueries,
    AccountOpeningService accountOpening,
    AccountQueryService accountQueries,
    BankRoleService bankRoles,
    TransactionApplicationService transactions,
    HistoryQueryService history,
    OperationQueryService operations,
    PersonalAccountCardPdfGenerator cards)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Function("Login")]
    public async Task<IActionResult> Login(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/v1/sessions")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync<LoginPayload>(request, cancellationToken);
        if (body is null)
            return Error(request, StatusCodes.Status400BadRequest, "INVALID_INPUT", "入力内容を確認してください。");

        var session = body.Mode switch
        {
            "admin" => await sessions.LoginAdminAsync(body.Name, cancellationToken),
            "account" => await sessions.LoginAccountAsync(body.EventCode, body.Name, cancellationToken),
            _ => null
        };
        if (session is null)
            return Error(request, StatusCodes.Status401Unauthorized, "NOT_AUTHENTICATED", "イベントコードと名前を確認してください。");

        return new OkObjectResult(SessionDto(session));
    }

    [Function("Logout")]
    public async Task<IActionResult> Logout(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "api/v1/sessions/current")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        await sessions.LogoutAsync(BearerToken(request), cancellationToken);
        return new StatusCodeResult(StatusCodes.Status204NoContent);
    }

    [Function("CreateEvent")]
    public async Task<IActionResult> CreateEvent(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/v1/events")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryOperationKey(request, out var key))
            return Error(request, StatusCodes.Status400BadRequest, "INVALID_INPUT", "操作キーを確認してください。");
        var body = await ReadBodyAsync<EventPayload>(request, cancellationToken);
        if (body is null)
            return Error(request, StatusCodes.Status400BadRequest, "INVALID_INPUT", "入力内容を確認してください。");

        var result = await eventCreation.CreateAsync(actor, key, body.Code, cancellationToken);
        if (result.Status == EventCreationStatus.Created && result.Event is not null)
        {
            request.HttpContext.Response.Headers.Location = "/api/v1/events";
            return new ObjectResult(result.Event) { StatusCode = StatusCodes.Status201Created };
        }
        return result.Status switch
        {
            EventCreationStatus.DuplicateCode => Error(request, StatusCodes.Status409Conflict, "DUPLICATE_EVENT", "このイベントコードはすでに使われています。"),
            EventCreationStatus.IdempotencyConflict => Error(request, StatusCodes.Status409Conflict, "IDEMPOTENCY_CONFLICT", "同じ操作キーが別の内容で使用されています。"),
            EventCreationStatus.Forbidden => Forbidden(request),
            EventCreationStatus.InvalidInput => InvalidInput(request),
            _ => TemporaryFailure(request)
        };
    }

    [Function("ListEvents")]
    public async Task<IActionResult> ListEvents(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "api/v1/events")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryPageSize(request, out var pageSize)) return InvalidInput(request);
        var cursor = Header(request, "Continuation-Token");
        var result = await eventQueries.GetPageAsync(actor, pageSize, cursor, cancellationToken);
        return result.Status switch
        {
            EventQueryStatus.Success when result.Page is not null => new OkObjectResult(new { items = result.Page.Items, nextCursor = result.Page.NextCursor }),
            EventQueryStatus.Forbidden => Forbidden(request),
            EventQueryStatus.InvalidInput or EventQueryStatus.InvalidCursor => InvalidInput(request),
            _ => TemporaryFailure(request)
        };
    }

    [Function("OpenAccount")]
    public async Task<IActionResult> OpenAccount(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/v1/events/{eventId}/accounts")] HttpRequest request,
        string eventId,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryOperationKey(request, out var key))
            return Error(request, StatusCodes.Status400BadRequest, "INVALID_INPUT", "操作キーを確認してください。");
        var body = await ReadBodyAsync<OpenAccountPayload>(request, cancellationToken);
        if (body is null || body.BankRole is null || !TryAccountKind(body.Kind, out var kind))
            return InvalidInput(request);

        AccountOpeningActor openingActor = actor.Kind == SessionPrincipalKind.Admin
            ? new AccountOpeningActor.Admin(actor.ActorId)
            : new AccountOpeningActor.BankEmployee(actor.ActorId, actor.EventId ?? string.Empty, actor.Number ?? string.Empty);
        var result = await accountOpening.OpenAsync(
            new OpenAccountCommand(openingActor, key, eventId, kind, body.Name ?? string.Empty, body.BankRole.Value), cancellationToken);
        if (result.Kind == AccountOpeningResultKind.Opened && result.Account is { } account)
        {
            var response = new AccountResponse(account.Number, eventId, KindName(account.Kind), account.Name,
                account.Balance.ToString(CultureInfo.InvariantCulture), account.BankRole);
            request.HttpContext.Response.Headers.Location = $"/api/v1/events/{Uri.EscapeDataString(eventId)}/accounts/{Uri.EscapeDataString(account.Number)}";
            return new ObjectResult(response) { StatusCode = StatusCodes.Status201Created };
        }
        if (result.Kind == AccountOpeningResultKind.OutcomeUnknown)
            return TemporaryFailure(request);
        return OpeningError(request, result.Error!.Value);
    }

    [Function("ListAccounts")]
    public async Task<IActionResult> ListAccounts(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "api/v1/events/{eventId}/accounts")] HttpRequest request,
        string eventId,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryPageSize(request, out var pageSize)) return InvalidInput(request);
        var result = await accountQueries.SearchAsync(actor, eventId, pageSize: pageSize,
            cursor: Header(request, "Continuation-Token"), cancellationToken: cancellationToken);
        return AccountPageResult(request, result);
    }

    [Function("SearchAccounts")]
    public async Task<IActionResult> SearchAccounts(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/v1/events/{eventId}/account-search")] HttpRequest request,
        string eventId,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        var body = await ReadBodyAsync<AccountSearchPayload>(request, cancellationToken);
        if (body is null || !TryPageSize(request, out var pageSize)) return InvalidInput(request);
        var result = await accountQueries.SearchAsync(actor, eventId, body.Number, body.Name,
            pageSize, body.Cursor, cancellationToken);
        return AccountPageResult(request, result);
    }

    [Function("GetAccount")]
    public async Task<IActionResult> GetAccount(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "api/v1/events/{eventId}/accounts/{number}")] HttpRequest request,
        string eventId,
        string number,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        var result = await accountQueries.GetAsync(actor, eventId, number, cancellationToken);
        if (result.Status != AccountQueryStatus.Success || result.Account is null)
            return AccountQueryError(request, result.Status);
        return new OkObjectResult(AccountDto(result.Account, includeBankRole: actor.Kind == SessionPrincipalKind.Admin || actor.BankRole));
    }

    [Function("SetBankRole")]
    public async Task<IActionResult> SetBankRole(
        [HttpTrigger(AuthorizationLevel.Anonymous, "patch", Route = "api/v1/events/{eventId}/accounts/{number}/bank-role")] HttpRequest request,
        string eventId,
        string number,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryOperationKey(request, out var key)) return InvalidInput(request);
        var body = await ReadBodyAsync<BankRolePayload>(request, cancellationToken);
        if (body?.Enabled is not { } enabled) return InvalidInput(request);
        var result = await bankRoles.SetAsync(actor, key, eventId, number, enabled, cancellationToken);
        if (result.Outcome == BankRoleOutcome.Updated)
            return new OkObjectResult(new { number, bankRole = result.Enabled });
        if (result.Outcome == BankRoleOutcome.OutcomeUnknown) return TemporaryFailure(request);
        return BankRoleErrorResult(request, result.Error!.Value);
    }

    [Function("GetAccountCard")]
    public async Task<IActionResult> GetAccountCard(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "api/v1/events/{eventId}/accounts/{number}/card")] HttpRequest request,
        string eventId,
        string number,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        var accountResult = await accountQueries.GetAsync(actor, eventId, number, cancellationToken);
        if (accountResult.Status != AccountQueryStatus.Success || accountResult.Account is null)
            return AccountQueryError(request, accountResult.Status);
        if (accountResult.Account.Kind != AccountKind.Person || (actor.Kind != SessionPrincipalKind.Admin && !actor.BankRole))
            return Forbidden(request);
        var eventResult = await eventQueries.GetByIdAsync(actor, eventId, cancellationToken);
        if (eventResult.Status != EventQueryStatus.Success || eventResult.Event is null)
            return eventResult.Status == EventQueryStatus.Forbidden ? Forbidden(request) : TemporaryFailure(request);

        var bytes = cards.Generate(new PersonalAccountCard(number, accountResult.Account.Name, eventResult.Event.Code));
        request.HttpContext.Response.Headers.ContentDisposition = "inline; filename=chanpay-card.pdf";
        return new FileContentResult(bytes, "application/pdf");
    }

    [Function("GetPaymentTarget")]
    public async Task<IActionResult> GetPaymentTarget(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/v1/events/{eventId}/payment-target")] HttpRequest request,
        string eventId,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        var body = await ReadBodyAsync<PaymentTargetPayload>(request, cancellationToken);
        if (body is null) return InvalidInput(request);
        var result = await accountQueries.PaymentTargetAsync(actor, eventId, body.EventCode, body.Nickname, cancellationToken);
        if (result.Status != AccountQueryStatus.Success || result.Target is null)
            return AccountQueryError(request, result.Status);
        return new OkObjectResult(new { number = result.Target.Number, name = result.Target.Name });
    }

    [Function("GetSalaryTarget")]
    public async Task<IActionResult> GetSalaryTarget(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "api/v1/events/{eventId}/salary-target/{number}")] HttpRequest request,
        string eventId,
        string number,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        var result = await accountQueries.SalaryTargetAsync(actor, eventId, number, cancellationToken);
        if (result.Status != AccountQueryStatus.Success || result.Target is null)
            return AccountQueryError(request, result.Status);
        return new OkObjectResult(new { number = result.Target.Number, name = result.Target.Name });
    }

    [Function("MakePayment")]
    public async Task<IActionResult> MakePayment(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/v1/events/{eventId}/payments")] HttpRequest request,
        string eventId,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryOperationKey(request, out var key)) return InvalidInput(request);
        var body = await ReadBodyAsync<PaymentPayload>(request, cancellationToken);
        if (body is null) return InvalidInput(request);
        var target = await accountQueries.PaymentTargetAsync(actor, eventId, body.EventCode, body.Nickname, cancellationToken);
        if (target.Status != AccountQueryStatus.Success || target.Target is null)
            return AccountQueryError(request, target.Status);

        var storeActor = new TransactionApplicationActor.Store(actor.ActorId, eventId, actor.Number ?? string.Empty);
        var result = await transactions.ExecuteAsync(new PaymentTransactionCommand(
            storeActor, key, eventId, target.Target.Number, body.Amount), cancellationToken);
        return await TransactionResultAsync(request, actor, key, result, cancellationToken);
    }

    [Function("PaySalary")]
    public async Task<IActionResult> PaySalary(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/v1/events/{eventId}/salaries")] HttpRequest request,
        string eventId,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryOperationKey(request, out var key)) return InvalidInput(request);
        var body = await ReadBodyAsync<SalaryPayload>(request, cancellationToken);
        if (body is null) return InvalidInput(request);
        var storeActor = new TransactionApplicationActor.Store(actor.ActorId, eventId, actor.Number ?? string.Empty);
        var result = await transactions.ExecuteAsync(new SalaryTransactionCommand(
            storeActor, key, eventId, body.DestinationNumber ?? string.Empty, body.Amount), cancellationToken);
        return await TransactionResultAsync(request, actor, key, result, cancellationToken);
    }

    [Function("ApplyCashOperation")]
    public async Task<IActionResult> ApplyCashOperation(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/v1/events/{eventId}/cash-operations")] HttpRequest request,
        string eventId,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryOperationKey(request, out var key)) return InvalidInput(request);
        var body = await ReadBodyAsync<CashPayload>(request, cancellationToken);
        if (body is null) return InvalidInput(request);
        var bankActor = TransactionActorForBank(actor, eventId);
        TransactionApplicationCommand? command = body.Kind switch
        {
            "deposit" => new DepositTransactionCommand(bankActor, key, eventId, body.Number ?? string.Empty, body.Amount),
            "withdrawal" => new WithdrawalTransactionCommand(bankActor, key, eventId, body.Number ?? string.Empty, body.Amount),
            _ => null
        };
        if (command is null) return InvalidInput(request);
        var result = await transactions.ExecuteAsync(command, cancellationToken);
        return await TransactionResultAsync(request, actor, key, result, cancellationToken);
    }

    [Function("ReverseTransaction")]
    public async Task<IActionResult> ReverseTransaction(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "api/v1/events/{eventId}/transactions/{transactionId}/reversal")] HttpRequest request,
        string eventId,
        string transactionId,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryOperationKey(request, out var key)) return InvalidInput(request);
        var body = await ReadBodyAsync<EmptyPayload>(request, cancellationToken);
        if (body is null) return InvalidInput(request);
        var result = await transactions.ExecuteAsync(new ReversalTransactionCommand(
            TransactionActorForBank(actor, eventId), key, eventId, transactionId), cancellationToken);
        return await TransactionResultAsync(request, actor, key, result, cancellationToken);
    }

    [Function("GetEventTransactions")]
    public async Task<IActionResult> GetEventTransactions(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "api/v1/events/{eventId}/transactions")] HttpRequest request,
        string eventId,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryPageSize(request, out var pageSize)) return InvalidInput(request);
        var result = await history.GetAsync(actor, eventId, null, pageSize, Header(request, "Continuation-Token"), cancellationToken);
        return HistoryPageResult(request, result);
    }

    [Function("GetAccountTransactions")]
    public async Task<IActionResult> GetAccountTransactions(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "api/v1/events/{eventId}/accounts/{number}/transactions")] HttpRequest request,
        string eventId,
        string number,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryPageSize(request, out var pageSize)) return InvalidInput(request);
        var result = await history.GetAsync(actor, eventId, number, pageSize, Header(request, "Continuation-Token"), cancellationToken);
        return HistoryPageResult(request, result);
    }

    [Function("GetCurrentOperation")]
    public async Task<IActionResult> GetCurrentOperation(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "api/v1/operations/current")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        var actor = await RequireActorAsync(request, cancellationToken);
        if (actor is null) return Unauthorized(request);
        if (!TryOperationKey(request, out var key)) return InvalidInput(request);
        var result = await operations.GetAsync(actor, key, cancellationToken);
        if (result.Status == OperationQueryStatus.Found && result.Operation is { } operation)
            return new ObjectResult(new { state = operation.State.ToString().ToLowerInvariant(), httpStatus = operation.HttpStatus, result = operation.Result });
        return result.Status switch
        {
            OperationQueryStatus.NotFound => Error(request, StatusCodes.Status404NotFound, "OPERATION_NOT_FOUND", "操作結果はまだ確認できません。"),
            OperationQueryStatus.Forbidden => Forbidden(request),
            OperationQueryStatus.InvalidInput => InvalidInput(request),
            _ => TemporaryFailure(request)
        };
    }

    private async Task<IActionResult> TransactionResultAsync(
        HttpRequest request,
        SessionPrincipal actor,
        Guid key,
        TransactionApplicationResult result,
        CancellationToken cancellationToken)
    {
        if (result.Kind == TransactionApplicationResultKind.OutcomeUnknown)
            return TemporaryFailure(request);
        if (result.Kind == TransactionApplicationResultKind.Rejected)
            return TransactionError(request, result.Error!.Value);
        var settled = await operations.GetAsync(actor, key, cancellationToken);
        if (settled.Status != OperationQueryStatus.Found || settled.Operation is null)
            return TemporaryFailure(request);
        request.HttpContext.Response.Headers.Location = $"/api/v1/events/{Uri.EscapeDataString(settled.Operation.EventId ?? string.Empty)}/transactions";
        return new ObjectResult(settled.Operation.Result) { StatusCode = settled.Operation.HttpStatus };
    }

    private IActionResult AccountPageResult(HttpRequest request, AccountQueryResult result)
    {
        if (result.Status != AccountQueryStatus.Success || result.Page is null)
            return AccountQueryError(request, result.Status);
        return new OkObjectResult(new
        {
            items = result.Page.Items.Select(item => AccountDto(item, includeBankRole: true)),
            nextCursor = result.Page.NextCursor
        });
    }

    private IActionResult HistoryPageResult(HttpRequest request, HistoryQueryResult result)
    {
        if (result.Status != HistoryQueryStatus.Success || result.Page is null)
        {
            return result.Status switch
            {
                HistoryQueryStatus.Forbidden => Forbidden(request),
                HistoryQueryStatus.NotFound => NotFound(request),
                HistoryQueryStatus.InvalidInput or HistoryQueryStatus.InvalidCursor => InvalidInput(request),
                _ => TemporaryFailure(request)
            };
        }
        return new OkObjectResult(new
        {
            items = result.Page.Items.Select(item => new
            {
                id = item.Id,
                kind = item.Kind.ToString().ToLowerInvariant(),
                occurredAt = item.OccurredAt,
                amount = item.Amount.ToString(CultureInfo.InvariantCulture),
                source = item.Source,
                destination = item.Destination,
                reversed = item.Reversed,
                originalTransactionId = item.OriginalTransactionId
            }),
            nextCursor = result.Page.NextCursor
        });
    }

    private async Task<SessionPrincipal?> RequireActorAsync(HttpRequest request, CancellationToken cancellationToken) =>
        await sessions.ResolveAsync(BearerToken(request), cancellationToken);

    private static async Task<T?> ReadBodyAsync<T>(HttpRequest request, CancellationToken cancellationToken) where T : class
    {
        if (request.ContentLength is 0) return null;
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(request.Body, JsonOptions, cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? BearerToken(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : null;
    }

    private static bool TryOperationKey(HttpRequest request, out Guid key) =>
        Guid.TryParse(Header(request, "Idempotency-Key"), out key) && key != Guid.Empty;

    private static string? Header(HttpRequest request, string name) => request.Headers.TryGetValue(name, out var values) ? values.ToString() : null;

    private static bool TryPageSize(HttpRequest request, out int pageSize)
    {
        var text = request.Query["pageSize"].ToString();
        if (string.IsNullOrEmpty(text))
        {
            pageSize = 20;
            return true;
        }
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out pageSize) && pageSize is >= 1 and <= 100;
    }

    private static object SessionDto(CreatedSession session) => new
    {
        sessionToken = session.Token,
        expiresAt = session.ExpiresAt,
        principal = new
        {
            kind = session.Principal.Kind.ToString().ToLowerInvariant(),
            number = session.Principal.Number,
            eventId = session.Principal.EventId,
            bankRole = session.Principal.BankRole
        }
    };

    private static object AccountDto(AccountDetails account, bool includeBankRole) => new
    {
        number = account.Number,
        eventId = account.EventId,
        kind = KindName(account.Kind),
        name = account.Name,
        balance = account.Balance.ToString(CultureInfo.InvariantCulture),
        bankRole = includeBankRole ? account.BankRole : (bool?)null
    };

    private static bool TryAccountKind(string? value, out AccountKind kind)
    {
        kind = value switch
        {
            "person" => AccountKind.Person,
            "business" => AccountKind.Business,
            _ => (AccountKind)(-1)
        };
        return kind is AccountKind.Person or AccountKind.Business;
    }

    private static string KindName(AccountKind kind) => kind switch
    {
        AccountKind.Person => "person",
        AccountKind.Business => "business",
        _ => throw new InvalidOperationException("Unknown account kind.")
    };

    private static TransactionApplicationActor TransactionActorForBank(SessionPrincipal actor, string eventId) =>
        actor.Kind == SessionPrincipalKind.Admin
            ? new TransactionApplicationActor.Admin(actor.ActorId)
            : new TransactionApplicationActor.BankEmployee(actor.ActorId, eventId, actor.Number ?? string.Empty);

    private IActionResult AccountQueryError(HttpRequest request, AccountQueryStatus status) => status switch
    {
        AccountQueryStatus.Forbidden => Forbidden(request),
        AccountQueryStatus.NotFound => NotFound(request),
        AccountQueryStatus.EventMismatch => Error(request, StatusCodes.Status409Conflict, "EVENT_MISMATCH", "イベントが一致しません。"),
        AccountQueryStatus.InvalidInput or AccountQueryStatus.InvalidCursor => InvalidInput(request),
        _ => TemporaryFailure(request)
    };

    private IActionResult OpeningError(HttpRequest request, AccountOpeningErrorCode error) => error switch
    {
        AccountOpeningErrorCode.Forbidden => Forbidden(request),
        AccountOpeningErrorCode.EventNotFound => NotFound(request),
        AccountOpeningErrorCode.DuplicateName => Error(request, StatusCodes.Status409Conflict, "DUPLICATE_NAME", "この名前はすでに使われています。"),
        AccountOpeningErrorCode.AccountNumbersExhausted => Error(request, StatusCodes.Status409Conflict, "ACCOUNT_NUMBERS_EXHAUSTED", "口座番号を発行できません。"),
        AccountOpeningErrorCode.IdempotencyConflict => Error(request, StatusCodes.Status409Conflict, "IDEMPOTENCY_CONFLICT", "同じ操作キーが別の内容で使用されています。"),
        AccountOpeningErrorCode.WrongAccountKind or AccountOpeningErrorCode.BankRoleNotAllowed => InvalidInput(request),
        AccountOpeningErrorCode.InvalidInput => InvalidInput(request),
        _ => TemporaryFailure(request)
    };

    private IActionResult BankRoleErrorResult(HttpRequest request, BankRoleError error) => error switch
    {
        BankRoleError.Forbidden => Forbidden(request),
        BankRoleError.AccountNotFound => NotFound(request),
        BankRoleError.WrongAccountKind => Error(request, StatusCodes.Status409Conflict, "WRONG_ACCOUNT_KIND", "銀行権限は個人口座にのみ設定できます。"),
        BankRoleError.InvalidInput => InvalidInput(request),
        BankRoleError.IdempotencyConflict => Error(request, StatusCodes.Status409Conflict, "IDEMPOTENCY_CONFLICT", "同じ操作キーが別の内容で使用されています。"),
        _ => TemporaryFailure(request)
    };

    private IActionResult TransactionError(HttpRequest request, TransactionApplicationErrorCode error) => error switch
    {
        TransactionApplicationErrorCode.InvalidInput or TransactionApplicationErrorCode.InvalidAmount => InvalidInput(request),
        TransactionApplicationErrorCode.Forbidden => Forbidden(request),
        TransactionApplicationErrorCode.EventMismatch => Error(request, StatusCodes.Status409Conflict, "EVENT_MISMATCH", "イベントが一致しません。"),
        TransactionApplicationErrorCode.AccountNotFound or TransactionApplicationErrorCode.OriginalTransactionNotFound => NotFound(request),
        TransactionApplicationErrorCode.WrongAccountKind => Error(request, StatusCodes.Status409Conflict, "WRONG_ACCOUNT_KIND", "この種類の口座では操作できません。"),
        TransactionApplicationErrorCode.InsufficientFunds => Error(request, StatusCodes.Status409Conflict, "INSUFFICIENT_FUNDS", "残高が足りません。"),
        TransactionApplicationErrorCode.ReversalNotAllowed => Error(request, StatusCodes.Status409Conflict, "REVERSAL_NOT_ALLOWED", "この取引は取消できません。"),
        TransactionApplicationErrorCode.AlreadyReversed => Error(request, StatusCodes.Status409Conflict, "ALREADY_REVERSED", "この取引はすでに取消されています。"),
        TransactionApplicationErrorCode.AccountMismatch => Error(request, StatusCodes.Status409Conflict, "ACCOUNT_MISMATCH", "取引の口座情報が一致しません。"),
        TransactionApplicationErrorCode.IdempotencyConflict => Error(request, StatusCodes.Status409Conflict, "IDEMPOTENCY_CONFLICT", "同じ操作キーが別の内容で使用されています。"),
        _ => TemporaryFailure(request)
    };

    private static IActionResult Error(HttpRequest request, int status, string code, string message) =>
        new ObjectResult(new ErrorEnvelope(new ErrorBody(code, message, null, request.HttpContext.TraceIdentifier))) { StatusCode = status };

    private static IActionResult Unauthorized(HttpRequest request) =>
        Error(request, StatusCodes.Status401Unauthorized, "NOT_AUTHENTICATED", "ログインし直してください。");

    private static IActionResult Forbidden(HttpRequest request) =>
        Error(request, StatusCodes.Status403Forbidden, "FORBIDDEN", "この操作を行う権限がありません。");

    private static IActionResult NotFound(HttpRequest request) =>
        Error(request, StatusCodes.Status404NotFound, "NOT_FOUND", "対象が見つかりません。");

    private static IActionResult InvalidInput(HttpRequest request) =>
        Error(request, StatusCodes.Status400BadRequest, "INVALID_INPUT", "入力内容を確認してください。");

    private static IActionResult TemporaryFailure(HttpRequest request) =>
        Error(request, StatusCodes.Status503ServiceUnavailable, "TEMPORARY_FAILURE", "処理結果を確認できません。操作キーを保持して結果を確認してください。");

    private sealed record LoginPayload(string? Mode, string? Name, string? EventCode);
    private sealed record EventPayload(string? Code);
    private sealed record OpenAccountPayload(string? Kind, string? Name, bool? BankRole);
    private sealed record AccountSearchPayload(string? Number, string? Name, string? Cursor);
    private sealed record BankRolePayload(bool? Enabled);
    private sealed record PaymentTargetPayload(string? EventCode, string? Nickname);
    private sealed record PaymentPayload(string? EventCode, string? Nickname, string? Amount);
    private sealed record SalaryPayload(string? DestinationNumber, string? Amount);
    private sealed record CashPayload(string? Number, string? Kind, string? Amount);
    private sealed record EmptyPayload;
    private sealed record ErrorEnvelope(ErrorBody Error);
    private sealed record ErrorBody(string Code, string Message, string? Field, string RequestId);
    private sealed record AccountResponse(string Number, string EventId, string Kind, string Name, string Balance, bool? BankRole);
}
