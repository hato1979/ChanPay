using System.Numerics;
using System.Text.Json;
using ChanPay.Domain;

namespace ChanPay.Application.Tests;

[TestClass]
public sealed class ServiceIntegrationTests
{
    [TestMethod]
    public async Task Admin_event_opening_store_login_payment_and_bank_reversal_share_one_store()
    {
        var store = new ServiceIntegrationStore();
        var clock = new IntegrationClock();
        var sessions = new SessionService(store, clock);
        var events = new EventCreationService(store);
        var openings = new AccountOpeningService(store);
        var transactions = new TransactionApplicationService(store, clock);
        var history = new HistoryQueryService(store);
        var accounts = new AccountQueryService(store);

        var adminLogin = await sessions.LoginAdminAsync("admin");
        Assert.IsNotNull(adminLogin);
        var admin = await sessions.ResolveAsync(adminLogin.Token);
        Assert.IsNotNull(admin);

        var created = await events.CreateAsync(admin, Guid.NewGuid(), " festival ");
        Assert.AreEqual(EventCreationStatus.Created, created.Status);
        var eventId = created.Event!.EventId;

        var customer = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"),
            Guid.NewGuid(),
            eventId,
            AccountKind.Person,
            "Mina",
            true));
        var shop = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"),
            Guid.NewGuid(),
            eventId,
            AccountKind.Business,
            "Toy Shop",
            false));
        Assert.AreEqual(AccountOpeningResultKind.Opened, customer.Kind);
        Assert.AreEqual(AccountOpeningResultKind.Opened, shop.Kind);
        Assert.AreEqual(BigInteger.Parse("3000"), store.Account(customer.Account!.Number).Balance);
        Assert.AreEqual(BigInteger.Zero, store.Account(shop.Account!.Number).Balance);

        var customerLogin = await sessions.LoginAccountAsync("festival", "Mina");
        var shopLogin = await sessions.LoginAccountAsync("festival", "Toy Shop");
        Assert.IsNotNull(customerLogin);
        Assert.IsNotNull(shopLogin);
        var bankPrincipal = await sessions.ResolveAsync(customerLogin.Token);
        var shopPrincipal = await sessions.ResolveAsync(shopLogin.Token);
        Assert.IsNotNull(bankPrincipal);
        Assert.IsNotNull(shopPrincipal);
        Assert.IsTrue(bankPrincipal.BankRole);
        Assert.AreEqual(customerLogin.Principal.ActorId, bankPrincipal.ActorId);

        var paymentTarget = await accounts.PaymentTargetAsync(
            shopPrincipal,
            eventId,
            " festival ",
            " Mina ");
        Assert.AreEqual(AccountQueryStatus.Success, paymentTarget.Status);
        Assert.AreEqual(customer.Account.Number, paymentTarget.Target!.Number);
        var payment = await transactions.ExecuteAsync(new PaymentTransactionCommand(
            new TransactionApplicationActor.Store(
                shopPrincipal.ActorId,
                shopPrincipal.EventId!,
                shopPrincipal.Number!),
            Guid.NewGuid(),
            eventId,
            paymentTarget.Target.Number,
            "1000"));
        Assert.AreEqual(TransactionApplicationResultKind.Succeeded, payment.Kind);
        Assert.AreEqual(BigInteger.Parse("2000"), store.Account(customer.Account.Number).Balance);
        Assert.AreEqual(BigInteger.Parse("1000"), store.Account(shop.Account.Number).Balance);

        clock.Now = clock.Now.AddSeconds(1);
        var reversal = await transactions.ExecuteAsync(new ReversalTransactionCommand(
            new TransactionApplicationActor.BankEmployee(
                bankPrincipal.ActorId,
                bankPrincipal.EventId!,
                bankPrincipal.Number!),
            Guid.NewGuid(),
            eventId,
            payment.TransactionId!));
        Assert.AreEqual(TransactionApplicationResultKind.Succeeded, reversal.Kind);
        Assert.AreEqual(BigInteger.Parse("3000"), store.Account(customer.Account.Number).Balance);
        Assert.AreEqual(BigInteger.Zero, store.Account(shop.Account.Number).Balance);

        var personHistory = await ReadAllHistoryAsync(
            history,
            bankPrincipal,
            eventId,
            customer.Account.Number,
            pageSize: 1);
        var shopHistory = await ReadAllHistoryAsync(
            history,
            shopPrincipal,
            eventId,
            shop.Account.Number,
            pageSize: 2);
        CollectionAssert.AreEqual(
            new[] { TransactionKind.Reversal, TransactionKind.Payment, TransactionKind.Opening },
            personHistory.Select(item => item.Kind).ToArray());
        CollectionAssert.AreEqual(
            new[] { TransactionKind.Reversal, TransactionKind.Payment, TransactionKind.Opening },
            shopHistory.Select(item => item.Kind).ToArray());
        Assert.IsTrue(personHistory.Single(item => item.Kind == TransactionKind.Payment).Reversed);
        var reversalHistory = personHistory.Single(item => item.Kind == TransactionKind.Reversal);
        Assert.AreEqual(BigInteger.Parse("1000"), reversalHistory.Amount);
        Assert.AreEqual(payment.TransactionId, reversalHistory.OriginalTransactionId);
    }

    [TestMethod]
    public async Task Revoked_bank_role_is_reloaded_and_prevents_banking_operations()
    {
        var store = new ServiceIntegrationStore();
        var sessions = new SessionService(store, new IntegrationClock());
        var events = new EventCreationService(store);
        var openings = new AccountOpeningService(store);
        var transactions = new TransactionApplicationService(store);
        var bankRoles = new BankRoleService(store);
        var history = new HistoryQueryService(store);
        var accounts = new AccountQueryService(store);
        var admin = new SessionPrincipal(SessionPrincipalKind.Admin, "admin", null, null, false);

        var created = await events.CreateAsync(admin, Guid.NewGuid(), "bank-event");
        var person = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"),
            Guid.NewGuid(),
            created.Event!.EventId,
            AccountKind.Person,
            "Banker",
            true));
        var login = await sessions.LoginAccountAsync("bank-event", "Banker");
        Assert.IsNotNull(login);
        Assert.IsTrue((await sessions.ResolveAsync(login.Token))!.BankRole);

        var revoked = await bankRoles.SetAsync(
            admin,
            Guid.NewGuid(),
            created.Event.EventId,
            person.Account!.Number,
            false);
        Assert.AreEqual(BankRoleOutcome.Updated, revoked.Outcome);
        Assert.IsFalse(revoked.Enabled);
        Assert.IsFalse(store.BankRole(person.Account.Number));

        var refreshed = await sessions.ResolveAsync(login.Token);
        Assert.IsNotNull(refreshed);
        Assert.IsFalse(refreshed.BankRole);
        var eventHistory = await history.GetAsync(refreshed, created.Event.EventId, null);
        var ownHistory = await history.GetAsync(
            refreshed,
            created.Event.EventId,
            person.Account.Number);
        Assert.AreEqual(HistoryQueryStatus.Forbidden, eventHistory.Status);
        Assert.AreEqual(HistoryQueryStatus.Success, ownHistory.Status);
        Assert.AreEqual(TransactionKind.Opening, ownHistory.Page!.Items.Single().Kind);
        Assert.AreEqual(
            AccountQueryStatus.Forbidden,
            (await accounts.SearchAsync(refreshed, created.Event.EventId)).Status);
        Assert.AreEqual(
            AccountQueryStatus.Success,
            (await accounts.GetAsync(refreshed, created.Event.EventId, person.Account.Number)).Status);

        var opening = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.BankEmployee(refreshed.ActorId, refreshed.EventId!, refreshed.Number!),
            Guid.NewGuid(),
            created.Event.EventId,
            AccountKind.Person,
            "Must not open",
            false));
        var deposit = await transactions.ExecuteAsync(new DepositTransactionCommand(
            new TransactionApplicationActor.BankEmployee(
                refreshed.ActorId,
                refreshed.EventId!,
                refreshed.Number!),
            Guid.NewGuid(),
            created.Event.EventId,
            person.Account.Number,
            "10"));

        Assert.AreEqual(AccountOpeningErrorCode.Forbidden, opening.Error);
        Assert.AreEqual(TransactionApplicationErrorCode.Forbidden, deposit.Error);
        Assert.AreEqual(BigInteger.Parse("3000"), store.Account(person.Account.Number).Balance);
        Assert.AreEqual(1, store.HistoryFor(person.Account.Number).Count);
    }

    [TestMethod]
    public async Task Bank_employee_can_revoke_own_role_and_then_only_keep_own_history()
    {
        var store = new ServiceIntegrationStore();
        var sessions = new SessionService(store, new IntegrationClock());
        var events = new EventCreationService(store);
        var openings = new AccountOpeningService(store);
        var roles = new BankRoleService(store);
        var history = new HistoryQueryService(store);
        var admin = new SessionPrincipal(SessionPrincipalKind.Admin, "admin", null, null, false);
        var created = await events.CreateAsync(admin, Guid.NewGuid(), "self-revoke");
        var banker = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"),
            Guid.NewGuid(),
            created.Event!.EventId,
            AccountKind.Person,
            "Self Banker",
            true));
        var login = await sessions.LoginAccountAsync("self-revoke", "Self Banker");
        Assert.IsNotNull(login);
        var principal = await sessions.ResolveAsync(login.Token);
        Assert.IsNotNull(principal);

        var selfRevoke = await roles.SetAsync(
            principal,
            Guid.NewGuid(),
            created.Event.EventId,
            banker.Account!.Number,
            false);
        Assert.AreEqual(BankRoleOutcome.Updated, selfRevoke.Outcome);
        Assert.IsFalse(store.BankRole(banker.Account.Number));

        var refreshed = await sessions.ResolveAsync(login.Token);
        Assert.IsNotNull(refreshed);
        Assert.IsFalse(refreshed.BankRole);
        var denied = await history.GetAsync(refreshed, created.Event.EventId, null);
        var own = await history.GetAsync(refreshed, created.Event.EventId, banker.Account.Number);
        Assert.AreEqual(HistoryQueryStatus.Forbidden, denied.Status);
        Assert.AreEqual(HistoryQueryStatus.Success, own.Status);
        Assert.AreEqual(TransactionKind.Opening, own.Page!.Items.Single().Kind);
    }

    [TestMethod]
    public async Task History_cursor_rejects_another_actor_event_or_account_scope()
    {
        var store = new ServiceIntegrationStore();
        var history = new HistoryQueryService(store);
        var events = new EventCreationService(store);
        var openings = new AccountOpeningService(store);
        var admin = new SessionPrincipal(SessionPrincipalKind.Admin, "admin", null, null, false);
        var created = await events.CreateAsync(admin, Guid.NewGuid(), "cursor-event");
        var first = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"), Guid.NewGuid(), created.Event!.EventId,
            AccountKind.Person, "First", true));
        var second = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"), Guid.NewGuid(), created.Event.EventId,
            AccountKind.Business, "Second", false));
        var actor = new SessionPrincipal(
            SessionPrincipalKind.Person,
            $"{created.Event.EventId}:{first.Account!.Number}",
            created.Event.EventId,
            first.Account.Number,
            true);

        var page = await history.GetAsync(
            admin, created.Event.EventId, first.Account.Number, pageSize: 1);
        Assert.IsNull(page.Page!.NextCursor);
        page = await history.GetAsync(admin, created.Event.EventId, null, pageSize: 1);
        var cursor = page.Page!.NextCursor;
        Assert.IsNotNull(cursor);

        var otherAccount = await history.GetAsync(
            admin, created.Event.EventId, second.Account!.Number, cursor: cursor);
        var otherActor = await history.GetAsync(
            actor, created.Event.EventId, null, cursor: cursor);
        var otherEvent = await history.GetAsync(
            admin, "another-event", null, cursor: cursor);
        var missingEvent = await history.GetAsync(admin, "another-event", null);
        Assert.AreEqual(HistoryQueryStatus.InvalidCursor, otherAccount.Status);
        Assert.AreEqual(HistoryQueryStatus.InvalidCursor, otherActor.Status);
        Assert.AreEqual(HistoryQueryStatus.InvalidCursor, otherEvent.Status);
        Assert.AreEqual(HistoryQueryStatus.NotFound, missingEvent.Status);
    }

    [TestMethod]
    public async Task Account_queries_resolve_salary_and_reject_foreign_details_and_cursor_reuse()
    {
        var store = new ServiceIntegrationStore();
        var sessions = new SessionService(store, new IntegrationClock());
        var events = new EventCreationService(store);
        var openings = new AccountOpeningService(store);
        var accounts = new AccountQueryService(store);
        var admin = new SessionPrincipal(SessionPrincipalKind.Admin, "admin", null, null, false);

        var localEvent = await events.CreateAsync(admin, Guid.NewGuid(), "local-query");
        var foreignEvent = await events.CreateAsync(admin, Guid.NewGuid(), "foreign-query");
        var customer = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"), Guid.NewGuid(), localEvent.Event!.EventId,
            AccountKind.Person, "Customer", true));
        var shop = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"), Guid.NewGuid(), localEvent.Event.EventId,
            AccountKind.Business, "Shop", false));
        var foreign = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"), Guid.NewGuid(), foreignEvent.Event!.EventId,
            AccountKind.Person, "Foreign", false));
        var customerLogin = await sessions.LoginAccountAsync("local-query", "Customer");
        var shopLogin = await sessions.LoginAccountAsync("local-query", "Shop");
        Assert.IsNotNull(customerLogin);
        Assert.IsNotNull(shopLogin);
        var bank = await sessions.ResolveAsync(customerLogin.Token);
        var shopPrincipal = await sessions.ResolveAsync(shopLogin.Token);
        Assert.IsNotNull(bank);
        Assert.IsNotNull(shopPrincipal);

        var salary = await accounts.SalaryTargetAsync(
            shopPrincipal, localEvent.Event.EventId, customer.Account!.Number);
        var foreignPayment = await accounts.PaymentTargetAsync(
            shopPrincipal, localEvent.Event.EventId, "foreign-query", "Foreign");
        var foreignSalary = await accounts.SalaryTargetAsync(
            shopPrincipal, localEvent.Event.EventId, foreign.Account!.Number);
        var otherBalance = await accounts.GetAsync(
            shopPrincipal, localEvent.Event.EventId, customer.Account.Number);
        var foreignBalance = await accounts.GetAsync(
            shopPrincipal, localEvent.Event.EventId, foreign.Account.Number);
        Assert.AreEqual(AccountQueryStatus.Success, salary.Status);
        Assert.AreEqual(customer.Account.Number, salary.Target!.Number);
        Assert.AreEqual(AccountQueryStatus.EventMismatch, foreignPayment.Status);
        Assert.AreEqual(AccountQueryStatus.NotFound, foreignSalary.Status);
        Assert.AreEqual(AccountQueryStatus.Forbidden, otherBalance.Status);
        Assert.AreEqual(AccountQueryStatus.Forbidden, foreignBalance.Status);

        var firstPage = await accounts.SearchAsync(
            admin, localEvent.Event.EventId, pageSize: 1);
        var cursor = firstPage.Page!.NextCursor;
        Assert.IsNotNull(cursor);
        var changedNumber = await accounts.SearchAsync(
            admin, localEvent.Event.EventId, number: customer.Account.Number, cursor: cursor);
        var changedName = await accounts.SearchAsync(
            admin, localEvent.Event.EventId, name: "Shop", cursor: cursor);
        var changedActor = await accounts.SearchAsync(
            bank, localEvent.Event.EventId, cursor: cursor);
        var changedEvent = await accounts.SearchAsync(
            admin, foreignEvent.Event.EventId, cursor: cursor);
        Assert.AreEqual(AccountQueryStatus.InvalidCursor, changedNumber.Status);
        Assert.AreEqual(AccountQueryStatus.InvalidCursor, changedName.Status);
        Assert.AreEqual(AccountQueryStatus.InvalidCursor, changedActor.Status);
        Assert.AreEqual(AccountQueryStatus.InvalidCursor, changedEvent.Status);
    }

    [TestMethod]
    public async Task Settled_operations_store_web_compatible_success_and_rejection_responses()
    {
        var store = new ServiceIntegrationStore();
        var events = new EventCreationService(store);
        var openings = new AccountOpeningService(store);
        var transactions = new TransactionApplicationService(store);
        var roles = new BankRoleService(store);
        var queries = new OperationQueryService(store);
        var admin = new SessionPrincipal(SessionPrincipalKind.Admin, "admin", null, null, false);
        var eventKey = Guid.NewGuid();
        var openingKey = Guid.NewGuid();
        var paymentKey = Guid.NewGuid();
        var salaryKey = Guid.NewGuid();
        var depositKey = Guid.NewGuid();
        var withdrawalKey = Guid.NewGuid();
        var reversalKey = Guid.NewGuid();
        var roleKey = Guid.NewGuid();
        var failureKey = Guid.NewGuid();

        var created = await events.CreateAsync(admin, eventKey, "operation-event");
        var person = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"), openingKey, created.Event!.EventId,
            AccountKind.Person, "Operator", true));
        var shop = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"), Guid.NewGuid(), created.Event.EventId,
            AccountKind.Business, "Operation Shop", false));
        var personActor = new SessionPrincipal(
            SessionPrincipalKind.Person,
            $"{created.Event.EventId}:{person.Account!.Number}",
            created.Event.EventId,
            person.Account.Number,
            true);
        var shopActor = new SessionPrincipal(
            SessionPrincipalKind.Business,
            $"{created.Event.EventId}:{shop.Account!.Number}",
            created.Event.EventId,
            shop.Account.Number,
            false);
        var bankCommand = new TransactionApplicationActor.BankEmployee(
            personActor.ActorId, personActor.EventId!, personActor.Number!);
        var storeCommand = new TransactionApplicationActor.Store(
            shopActor.ActorId, shopActor.EventId!, shopActor.Number!);

        var payment = await transactions.ExecuteAsync(new PaymentTransactionCommand(
            storeCommand, paymentKey, created.Event.EventId, person.Account.Number, "100"));
        var salary = await transactions.ExecuteAsync(new SalaryTransactionCommand(
            storeCommand, salaryKey, created.Event.EventId, person.Account.Number, "40"));
        var deposit = await transactions.ExecuteAsync(new DepositTransactionCommand(
            bankCommand, depositKey, created.Event.EventId, person.Account.Number, "10"));
        var withdrawal = await transactions.ExecuteAsync(new WithdrawalTransactionCommand(
            bankCommand, withdrawalKey, created.Event.EventId, person.Account.Number, "5"));
        var reversal = await transactions.ExecuteAsync(new ReversalTransactionCommand(
            bankCommand, reversalKey, created.Event.EventId, payment.TransactionId!));
        var roleChange = await roles.SetAsync(
            personActor, roleKey, created.Event.EventId, person.Account.Number, true);
        var rejected = await transactions.ExecuteAsync(new WithdrawalTransactionCommand(
            bankCommand, failureKey, created.Event.EventId, person.Account.Number, "999999"));
        Assert.AreEqual(TransactionApplicationResultKind.Rejected, rejected.Kind);

        var eventResult = (await queries.GetAsync(admin, eventKey)).Operation!;
        var openingResult = (await queries.GetAsync(admin, openingKey)).Operation!;
        var paymentResult = (await queries.GetAsync(shopActor, paymentKey)).Operation!;
        var salaryResult = (await queries.GetAsync(shopActor, salaryKey)).Operation!;
        var depositResult = (await queries.GetAsync(personActor, depositKey)).Operation!;
        var withdrawalResult = (await queries.GetAsync(personActor, withdrawalKey)).Operation!;
        var reversalResult = (await queries.GetAsync(personActor, reversalKey)).Operation!;
        var roleResult = (await queries.GetAsync(personActor, roleKey)).Operation!;
        var failureResult = (await queries.GetAsync(personActor, failureKey)).Operation!;

        AssertOperation(eventResult, OperationState.Succeeded, OperationAccess.Admin, 201);
        Assert.AreEqual("operation-event", eventResult.Result.GetProperty("code").GetString());
        Assert.AreEqual(created.Event.EventId, eventResult.Result.GetProperty("eventId").GetString());
        AssertOperation(openingResult, OperationState.Succeeded, OperationAccess.Admin, 201);
        Assert.AreEqual(person.Account.Number, openingResult.Result.GetProperty("number").GetString());
        Assert.AreEqual(created.Event.EventId, openingResult.Result.GetProperty("eventId").GetString());
        Assert.AreEqual("Operator", openingResult.Result.GetProperty("name").GetString());
        Assert.AreEqual("3000", openingResult.Result.GetProperty("balance").GetString());
        Assert.AreEqual("person", openingResult.Result.GetProperty("kind").GetString());
        Assert.IsTrue(openingResult.Result.GetProperty("bankRole").GetBoolean());

        AssertTransferResult(paymentResult, payment.TransactionId!, "100", person.Account.Number, shop.Account.Number, OperationAccess.Store);
        AssertTransferResult(salaryResult, salary.TransactionId!, "40", shop.Account.Number, person.Account.Number, OperationAccess.Store);
        AssertCashResult(depositResult, deposit.TransactionId!, person.Account.Number, "deposit", "10", "2950");
        AssertCashResult(withdrawalResult, withdrawal.TransactionId!, person.Account.Number, "withdrawal", "5", "2945");
        AssertOperation(reversalResult, OperationState.Succeeded, OperationAccess.Bank, 201);
        Assert.AreEqual(reversal.TransactionId, reversalResult.Result.GetProperty("transactionId").GetString());
        Assert.AreEqual(payment.TransactionId, reversalResult.Result.GetProperty("originalTransactionId").GetString());
        Assert.AreEqual("100", reversalResult.Result.GetProperty("amount").GetString());
        AssertOperation(roleResult, OperationState.Succeeded, OperationAccess.Bank, 200);
        Assert.AreEqual(person.Account.Number, roleResult.Result.GetProperty("number").GetString());
        Assert.IsTrue(roleResult.Result.GetProperty("bankRole").GetBoolean());
        AssertOperation(failureResult, OperationState.Rejected, OperationAccess.Bank, 409);
        Assert.AreEqual("INSUFFICIENT_FUNDS", failureResult.Result.GetProperty("error").GetProperty("code").GetString());

        var missing = await queries.GetAsync(personActor, Guid.NewGuid());
        var foreign = await queries.GetAsync(personActor with { ActorId = "another-principal" }, paymentKey);
        Assert.AreEqual(OperationQueryStatus.NotFound, missing.Status);
        Assert.AreEqual(OperationQueryStatus.NotFound, foreign.Status);
        Assert.IsNull(missing.Operation);

        var revoked = await roles.SetAsync(
            admin, Guid.NewGuid(), created.Event.EventId, person.Account.Number, false);
        Assert.AreEqual(BankRoleOutcome.Updated, revoked.Outcome);
        Assert.AreEqual(
            OperationQueryStatus.Forbidden,
            (await queries.GetAsync(personActor, depositKey)).Status);
        Assert.AreEqual(
            OperationQueryStatus.Forbidden,
            (await queries.GetAsync(personActor, roleKey)).Status);
        Assert.AreEqual(OperationQueryStatus.Found, (await queries.GetAsync(admin, openingKey)).Status);
    }

    [TestMethod]
    public async Task Same_principal_and_operation_key_conflicts_across_operation_types()
    {
        var store = new ServiceIntegrationStore();
        var events = new EventCreationService(store);
        var openings = new AccountOpeningService(store);
        var transactions = new TransactionApplicationService(store);
        var bankRoles = new BankRoleService(store);
        var admin = new SessionPrincipal(SessionPrincipalKind.Admin, "admin", null, null, false);
        var sharedKey = Guid.NewGuid();

        var created = await events.CreateAsync(admin, sharedKey, "namespace-event");
        Assert.AreEqual(EventCreationStatus.Created, created.Status);
        var existingAccount = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"),
            Guid.NewGuid(),
            created.Event!.EventId,
            AccountKind.Person,
            "Existing",
            false));
        Assert.AreEqual(AccountOpeningResultKind.Opened, existingAccount.Kind);

        var collidingOpen = await openings.OpenAsync(new OpenAccountCommand(
            new AccountOpeningActor.Admin("admin"),
            sharedKey,
            created.Event.EventId,
            AccountKind.Business,
            "Collision",
            false));
        var collidingTransaction = await transactions.ExecuteAsync(new DepositTransactionCommand(
            new TransactionApplicationActor.Admin("admin"),
            sharedKey,
            created.Event.EventId,
            existingAccount.Account!.Number,
            "5"));
        var collidingRole = await bankRoles.SetAsync(
            admin,
            sharedKey,
            created.Event.EventId,
            existingAccount.Account.Number,
            true);

        Assert.AreEqual(AccountOpeningResultKind.Rejected, collidingOpen.Kind);
        Assert.AreEqual(AccountOpeningErrorCode.IdempotencyConflict, collidingOpen.Error);
        Assert.AreEqual(TransactionApplicationResultKind.Rejected, collidingTransaction.Kind);
        Assert.AreEqual(TransactionApplicationErrorCode.IdempotencyConflict, collidingTransaction.Error);
        Assert.AreEqual(BankRoleOutcome.Rejected, collidingRole.Outcome);
        Assert.AreEqual(BankRoleError.IdempotencyConflict, collidingRole.Error);
        Assert.IsFalse(store.BankRole(existingAccount.Account.Number));
        Assert.AreEqual(BigInteger.Parse("3000"), store.Account(existingAccount.Account.Number).Balance);
        Assert.AreEqual(1, store.HistoryFor(existingAccount.Account.Number).Count);
    }

    private static void AssertOperation(
        SettledOperation operation,
        OperationState state,
        OperationAccess access,
        int httpStatus)
    {
        Assert.AreEqual(state, operation.State);
        Assert.AreEqual(access, operation.Access);
        Assert.AreEqual(httpStatus, operation.HttpStatus);
        Assert.AreEqual(JsonValueKind.Object, operation.Result.ValueKind);
    }

    private static void AssertTransferResult(
        SettledOperation operation,
        string transactionId,
        string amount,
        string sourceNumber,
        string destinationNumber,
        OperationAccess access)
    {
        AssertOperation(operation, OperationState.Succeeded, access, 201);
        Assert.AreEqual(transactionId, operation.Result.GetProperty("transactionId").GetString());
        Assert.AreEqual(amount, operation.Result.GetProperty("amount").GetString());
        Assert.AreEqual(sourceNumber, operation.Result.GetProperty("source").GetProperty("number").GetString());
        Assert.AreEqual(destinationNumber, operation.Result.GetProperty("destination").GetProperty("number").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(operation.Result.GetProperty("source").GetProperty("name").GetString()));
        Assert.IsFalse(string.IsNullOrWhiteSpace(operation.Result.GetProperty("destination").GetProperty("name").GetString()));
    }

    private static void AssertCashResult(
        SettledOperation operation,
        string transactionId,
        string number,
        string kind,
        string amount,
        string balance)
    {
        AssertOperation(operation, OperationState.Succeeded, OperationAccess.Bank, 201);
        Assert.AreEqual(transactionId, operation.Result.GetProperty("transactionId").GetString());
        Assert.AreEqual(number, operation.Result.GetProperty("number").GetString());
        Assert.AreEqual(kind, operation.Result.GetProperty("kind").GetString());
        Assert.AreEqual(amount, operation.Result.GetProperty("amount").GetString());
        Assert.AreEqual(balance, operation.Result.GetProperty("balance").GetString());
    }

    private static async Task<IReadOnlyList<HistoryItem>> ReadAllHistoryAsync(
        HistoryQueryService service,
        SessionPrincipal actor,
        string eventId,
        string accountNumber,
        int pageSize)
    {
        var items = new List<HistoryItem>();
        string? cursor = null;
        do
        {
            var result = await service.GetAsync(
                actor,
                eventId,
                accountNumber,
                pageSize,
                cursor);
            Assert.AreEqual(HistoryQueryStatus.Success, result.Status);
            items.AddRange(result.Page!.Items);
            cursor = result.Page.NextCursor;
        }
        while (cursor is not null);
        return items;
    }

    private sealed class IntegrationClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
