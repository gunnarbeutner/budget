using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using OpenBudget.Auth;
using OpenBudget.Models;
using OpenBudget.Payments;
using OpenBudget.Services;

namespace OpenBudget.Api;

/// <summary>
/// The payments API under <c>/api/payments/v1/</c> (docs/payments-api.md). Off unless <c>PaymentsApi:Enabled</c> is true
/// (then every <c>/api/payments/</c> path answers 404). It only takes access tokens for its own audience
/// (<see cref="OidcSignIn.PaymentsJwtScheme"/>): never the login cookie, API tokens or the MCP API's access tokens.
/// </summary>
public static class PaymentsApiEndpoints
{
    public const string BasePath = "/api/payments/v1";

    private const int MaxBodyBytes = 16 * 1024;

    public static IServiceCollection AddPayments(this IServiceCollection services)
    {
        services.AddSingleton(new PaymentOptions());
        services.AddSingleton<PaymentStore>();
        services.AddSingleton<InvoiceLinks>();
        services.AddSingleton<BookingDocuments>();
        services.AddSingleton<InvoiceStore>();
        services.AddSingleton<PaymentService>();
        services.AddHostedService(sp => sp.GetRequiredService<PaymentService>());
        services.AddScoped<PaymentMatchService>();
        return services;
    }

    /// <summary>With the API off, its paths answer 404 before authentication runs. Goes before UseRouting.</summary>
    public static IApplicationBuilder UsePaymentsApiGate(this WebApplication app)
    {
        if (PaymentsApiOptions.Enabled(app.Configuration)) return app;
        return app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api/payments", StringComparison.OrdinalIgnoreCase))
            {
                await WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "not_found", "The payments API is not enabled.");
                return;
            }
            await next(ctx);
        });
    }

    public static void MapPaymentsApi(this WebApplication app)
    {
        var config = app.Configuration;
        if (!PaymentsApiOptions.Enabled(config)) return;
        var publicUrl = PaymentsApiOptions.PublicAddress(config)!;

        var policy = new AuthorizationPolicyBuilder(OidcSignIn.PaymentsJwtScheme).RequireAuthenticatedUser().Build();
        var api = app.MapGroup(BasePath).RequireAuthorization(policy).DisableAntiforgery();
        // Each request acts for the token's user: the user-scoped services resolve their access scope from it.
        api.AddEndpointFilter(async (ctx, next) =>
        {
            ctx.HttpContext.RequestServices.GetRequiredService<ActingUser>().Set(UserId(ctx.HttpContext));
            ctx.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(ctx);
        });

        api.MapGet("/accounts", async (HttpContext http, PaymentService payments, CancellationToken ct) => Results.Ok(new
        {
            accounts = (await payments.AccountsAsync(UserId(http), ct)).Where(a => a.Ready)
                .Select(a => new { id = a.Id.ToString(CultureInfo.InvariantCulture), name = a.Name, bank = "ING", ibanEnd = a.Iban[^4..], project = a.Project, shared = a.Shared }),
        }));

        api.MapPost("/matches", async (HttpContext http, PaymentMatchService matches, CancellationToken ct) =>
        {
            using var body = await ReadBodyAsync(http.Request, ct);
            if (body == null) return Invalid(null);
            var invoice = PaymentValidation.ReadDetails(body.RootElement, out var field);
            if (invoice == null || (field = PaymentValidation.Invalid(invoice)) != null) return Invalid(field);
            return await matches.FindAsync(UserId(http), invoice, ct) is { } found ? Results.Ok(found) : Unavailable();
        });

        api.MapPut("/payments/{id}", async (string id, HttpContext http, PaymentService payments, PaymentStore store, TimeProvider time, CancellationToken ct) =>
        {
            if (!Guid.TryParseExact(id, "D", out var paymentId)) return NotFound();
            var userId = UserId(http);
            using var body = await ReadBodyAsync(http.Request, ct);
            if (body == null) return Invalid(null);
            var root = body.RootElement;
            if (PaymentValidation.Text(root, "accountId") is not { } accountId) return Invalid("accountId");
            if (PaymentValidation.ReadDetails(root, out var field) is not { } details) return Invalid(field);
            if (PaymentValidation.Text(root, "executionDate") is not { } dateText) return Invalid("executionDate");
            // required by the API, but it does nothing any more
            if (!root.TryGetProperty("allowDuplicate", out var allow) || allow.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Invalid(null);
            var instant = false;
            if (root.TryGetProperty("instant", out var instantValue) && instantValue.ValueKind != JsonValueKind.Null)
            {
                if (instantValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Invalid("instant");
                instant = instantValue.GetBoolean();
            }
            var request = new PaymentRequest(accountId, details, dateText, instant);

            // A repeated request gets its payment, even if it wouldn't be valid any more (its date has passed, say).
            if (await store.FindExistingAsync(userId, paymentId, request, ct) is { } known) return Created(store, known.Result, known.Payment);

            if (PaymentValidation.Invalid(details) is { } invalid) return Invalid(invalid);
            if (PaymentValidation.ExecutionDate(dateText, time.GetUtcNow()) is not { } date) return Invalid("executionDate");
            var account = (await payments.AccountsAsync(userId, ct)).Find(a => a.Id.ToString(CultureInfo.InvariantCulture) == accountId);
            if (account == null) return Invalid("accountId");
            if (!account.Ready || !payments.BrowserAvailable) return Unavailable();

            // Not cancelled when the client hangs up: a payment that was saved must also start.
            var (result, payment) = await store.CreateAsync(userId, paymentId, request, date, account.Id, account.LoginId, CancellationToken.None);
            if (result == PaymentCreation.Created) payments.Start(payment!);
            return Created(store, result, payment);
        });

        api.MapGet("/payments/{id}", async (string id, HttpContext http, PaymentStore store, CancellationToken ct) =>
            Guid.TryParseExact(id, "D", out var paymentId) && await store.GetAsync(UserId(http), paymentId, ct) is { } payment
                ? Results.Ok(View(store, payment))
                : NotFound());

        api.MapPost("/payments/{id}/cancel", async (string id, HttpContext http, PaymentService payments, PaymentStore store) =>
        {
            if (!Guid.TryParseExact(id, "D", out var paymentId)) return NotFound();
            await payments.CancelAsync(UserId(http), paymentId);
            return await store.GetAsync(UserId(http), paymentId) is not { } payment ? NotFound()
                : payment.State == PaymentState.Cancelled ? Results.Ok(View(store, payment))
                : Error(StatusCodes.Status409Conflict, "too_late", "The payment can't be cancelled any more.");
        });

        api.MapPost("/payments/{id}/name", async (string id, NameChoice? body, HttpContext http, PaymentService payments, PaymentStore store) =>
        {
            if (!Guid.TryParseExact(id, "D", out var paymentId) || await store.GetAsync(UserId(http), paymentId) is null) return NotFound();
            if (body?.Option is not (0 or 1)) return Error(StatusCodes.Status400BadRequest, "invalid_option", "option must be 0 or 1.");
            var chosen = await payments.ChooseNameAsync(UserId(http), paymentId, body.Option.Value);
            return await store.GetAsync(UserId(http), paymentId) is not { } payment ? NotFound()
                : chosen ? Results.Ok(View(store, payment))
                : Error(StatusCodes.Status409Conflict, "no_name_choice", "The payment doesn't wait for a choice of the name.");
        });

        api.MapPost("/payments/{id}/continue", async (string id, HttpContext http, PaymentService payments, PaymentStore store) =>
        {
            if (!Guid.TryParseExact(id, "D", out var paymentId) || await store.GetAsync(UserId(http), paymentId) is null) return NotFound();
            var went = await payments.ContinueAnywayAsync(UserId(http), paymentId);
            return await store.GetAsync(UserId(http), paymentId) is not { } payment ? NotFound()
                : went ? Results.Ok(View(store, payment))
                : Error(StatusCodes.Status409Conflict, "no_name_warning", "The payment doesn't wait at ING's name warning.");
        });

        // ---- invoices to pay ----

        api.MapGet("/invoices", async (HttpContext http, InvoiceStore invoices, CancellationToken ct) => Results.Ok(new
        {
            invoices = (await invoices.ListOpenAsync(UserId(http), ct)).Where(v => v.Details != null).Select(InvoiceJson),
        }));

        api.MapPut("/invoices/{fingerprint}", async (string fingerprint, HttpContext http, PaymentService payments, InvoiceStore invoices, CancellationToken ct) =>
        {
            if (!IsFingerprint(fingerprint)) return NotFound();
            var userId = UserId(http);
            using var body = await ReadBodyAsync(http.Request, ct);
            if (body == null) return Invalid(null);
            var root = body.RootElement;
            // A known invoice is returned as it is, whatever the request says.
            if (await invoices.FindAsync(userId, fingerprint, ct) is { } known) return await InvoiceResultAsync(invoices, userId, known, StatusCodes.Status200OK, ct);

            if (PaymentValidation.Text(root, "accountId") is not { } accountId) return Invalid("accountId");
            if (PaymentValidation.ReadDetails(root, out var field) is not { } details) return Invalid(field);
            if (PaymentValidation.Invalid(details) is { } invalid) return Invalid(invalid);
            if (!OptionalText(root, "invoiceNumber", PaymentValidation.MaxPurpose, out var invoiceNumber)) return Invalid("invoiceNumber");
            if (!OptionalText(root, "dueDate", 10, out var dueText)) return Invalid("dueDate");
            DateOnly? due = null;
            if (dueText != null && (due = PaymentValidation.ParseDate(dueText)) == null) return Invalid("dueDate");
            if (!ReadFile(root, out var file)) return Invalid("file");
            if (await PayableAsync(payments, userId, accountId, ct) is not { } account) return Invalid("accountId");

            var (result, invoice) = await invoices.CreateAsync(userId, fingerprint, account.Id,
                new InvoiceDetails(details.Recipient, details.Iban, details.Purpose, invoiceNumber, file), details.Cents, details.Currency, due, CancellationToken.None);
            return result switch
            {
                InvoiceResult.Created => await InvoiceResultAsync(invoices, userId, invoice!, StatusCodes.Status201Created, ct),
                InvoiceResult.Existing => await InvoiceResultAsync(invoices, userId, invoice!, StatusCodes.Status200OK, ct),
                InvoiceResult.Conflict => Error(StatusCodes.Status409Conflict, "duplicate", "This invoice is already on that account."),
                _ => Invalid("accountId"),
            };
        });

        api.MapPut("/invoices/{fingerprint}/account", async (string fingerprint, HttpContext http, PaymentService payments, InvoiceStore invoices, CancellationToken ct) =>
        {
            if (!IsFingerprint(fingerprint)) return NotFound();
            var userId = UserId(http);
            using var body = await ReadBodyAsync(http.Request, ct);
            if (body == null) return Invalid(null);
            if (PaymentValidation.Text(body.RootElement, "accountId") is not { } accountId) return Invalid("accountId");
            if (await invoices.FindAsync(userId, fingerprint, ct) == null) return NotFound();
            if (await PayableAsync(payments, userId, accountId, ct) is not { } account) return Invalid("accountId");
            var (result, invoice) = await invoices.MoveAsync(userId, fingerprint, account.Id, CancellationToken.None);
            return result switch
            {
                InvoiceResult.Existing => await InvoiceResultAsync(invoices, userId, invoice!, StatusCodes.Status200OK, ct),
                InvoiceResult.Conflict when invoice?.State != InvoiceState.Open => Error(StatusCodes.Status409Conflict, "not_open", "The invoice isn't open any more."),
                InvoiceResult.Conflict => Error(StatusCodes.Status409Conflict, "duplicate", "This invoice is already on that account."),
                _ => NotFound(),
            };
        });

        api.MapPost("/invoices/{fingerprint}/reopen", async (string fingerprint, HttpContext http, InvoiceStore invoices, CancellationToken ct) =>
        {
            if (!IsFingerprint(fingerprint)) return NotFound();
            var userId = UserId(http);
            return await invoices.ReopenAsync(userId, fingerprint, CancellationToken.None) switch
            {
                InvoiceResult.Existing when await invoices.FindAsync(userId, fingerprint, ct) is { } invoice
                    => await InvoiceResultAsync(invoices, userId, invoice, StatusCodes.Status200OK, ct),
                InvoiceResult.Forbidden => Error(StatusCodes.Status403Forbidden, "forbidden", "Only the account's owner and editors can put it back on the list."),
                InvoiceResult.Conflict => Error(StatusCodes.Status409Conflict, "not_dismissed", "The invoice is paid."),
                _ => NotFound(),
            };
        });

        api.MapDelete("/invoices/{fingerprint}", async (string fingerprint, HttpContext http, InvoiceStore invoices, CancellationToken ct) =>
        {
            if (!IsFingerprint(fingerprint)) return NotFound();
            return await invoices.DismissAsync(UserId(http), fingerprint, CancellationToken.None) switch
            {
                InvoiceResult.Existing => Results.NoContent(),
                InvoiceResult.Forbidden => Error(StatusCodes.Status403Forbidden, "forbidden", "Only the account's owner and editors can dismiss it."),
                InvoiceResult.Conflict => Error(StatusCodes.Status409Conflict, "not_open", "The invoice isn't open any more."),
                _ => NotFound(),
            };
        });

        api.Map("/{**rest}", NotFound);

        IResult Created(PaymentStore store, PaymentCreation result, Payment? payment) => result switch
        {
            PaymentCreation.Created => Results.Json(View(store, payment!), statusCode: StatusCodes.Status202Accepted),
            PaymentCreation.Existing => Results.Ok(View(store, payment!)),
            PaymentCreation.IdConflict => Error(StatusCodes.Status409Conflict, "id_conflict", "This ID was already used."),
            PaymentCreation.Duplicate => Error(StatusCodes.Status409Conflict, "duplicate", "A payment with the same IBAN, amount and purpose is still open.",
                existing: payment),
            _ => Unavailable(),
        };

        object View(PaymentStore store, Payment p) => new
        {
            id = p.Id.ToString("D"),
            state = PaymentText.Of(p.State),
            approve = PaymentText.Approve(p),
            reason = p.Reason is { } reason ? PaymentText.Of(reason) : null,
            nameCheck = p.NameCheck is { } name ? PaymentText.Of(name) : null,
            // ING's own words for the owner (never logged): why it refused the form, or what an unknown page said
            message = store.Message(p),
            // ING's choice of the name: the options' texts while the owner is asked to choose (POST .../name)
            nameOptions = store.NameOptions(p),
            // the recipient's name as it's paid now: the requested one, or the one chosen on ING's choice of the name
            recipient = store.Details(p)?.Recipient,
            suggestedDate = p.SuggestedDate,
            transferType = p.TransferType,
            executionDate = p.ExecutionDate,
            instant = p.Instant,
            openUrl = publicUrl + "/payments/" + p.Id.ToString("D"),
            updatedAt = new DateTimeOffset(DateTime.SpecifyKind(p.UpdatedAt, DateTimeKind.Utc)),
        };
    }

    private static bool IsFingerprint(string text) =>
        text.Length == 64 && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    /// <summary>The account from <c>GET /accounts</c> with this id, or null.</summary>
    private static async Task<PaymentAccount?> PayableAsync(PaymentService payments, string userId, string accountId, CancellationToken ct) =>
        (await payments.AccountsAsync(userId, ct)).Find(a => a.Ready && a.Id.ToString(CultureInfo.InvariantCulture) == accountId);

    /// <summary>A missing or null field is null; false when it's something else than a string of at most <paramref name="max"/> characters.</summary>
    private static bool OptionalText(JsonElement body, string name, int max, out string? text)
    {
        text = null;
        if (!body.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return true;
        if (v.ValueKind != JsonValueKind.String) return false;
        text = v.GetString()!;
        return text.Length <= max && !text.Any(char.IsControl);
    }

    private static bool ReadFile(JsonElement body, out InvoiceFile? file)
    {
        file = null;
        if (!body.TryGetProperty("file", out var v) || v.ValueKind == JsonValueKind.Null) return true;
        if (v.ValueKind != JsonValueKind.Object) return false;
        if (!OptionalText(v, "libraryId", 200, out var library) || !OptionalText(v, "path", 1000, out var path)
            || library is not { Length: > 0 } || path is not { Length: > 0 }) return false;
        file = new InvoiceFile(library, path);
        return true;
    }

    private static async Task<IResult> InvoiceResultAsync(InvoiceStore invoices, string userId, OpenInvoice invoice, int status, CancellationToken ct)
    {
        var view = await invoices.DescribeAsync(userId, invoice, ct);
        return view.Details == null ? Unavailable() : Results.Json(InvoiceJson(view), statusCode: status);
    }

    private static object InvoiceJson(InvoiceView v)
    {
        var (i, d) = (v.Invoice, v.Details!);
        return new
        {
            fingerprint = i.Fingerprint,
            accountId = i.AccountId.ToString(CultureInfo.InvariantCulture),
            accountName = v.AccountName,
            project = v.Project,
            recipient = d.Recipient,
            iban = d.Iban,
            amount = InvoiceStore.Money(i.Cents),
            currency = i.Currency,
            purpose = d.Purpose,
            invoiceNumber = d.InvoiceNumber,
            dueDate = i.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            file = d.File == null ? null : new { libraryId = d.File.LibraryId, path = d.File.Path },
            addedBy = v.AddedBy,
            createdAt = new DateTimeOffset(DateTime.SpecifyKind(i.CreatedAt, DateTimeKind.Utc)),
            state = i.State switch { InvoiceState.Paid => "paid", InvoiceState.Dismissed => "dismissed", _ => "open" },
        };
    }

    private static string UserId(HttpContext http) =>
        http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("No user.");

    /// <summary>The body as a JSON object, or null. Parsed by hand, so that no framework error can repeat any of it.</summary>
    private static async Task<JsonDocument?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes) return null;
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        JsonDocument document;
        try { document = JsonDocument.Parse(buffer.ToArray()); }
        catch (JsonException) { return null; }
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        return null;
    }

    private static IResult NotFound() => Error(StatusCodes.Status404NotFound, "not_found", "Not found.");

    private static IResult Invalid(string? field) => Error(StatusCodes.Status422UnprocessableEntity, "invalid", "The request is not valid.", field);

    private static IResult Unavailable() => Error(StatusCodes.Status503ServiceUnavailable, "unavailable", "Payments are not available at the moment.");

    private static object Body(string code, string message, string? field = null, Payment? existing = null) => new
    {
        error = new
        {
            code,
            message,
            field,
            existingId = existing?.Id.ToString("D"),
            existingState = existing == null ? null : PaymentText.Of(existing.State),
        },
    };

    private static IResult Error(int status, string code, string message, string? field = null, Payment? existing = null) =>
        Results.Json(Body(code, message, field, existing), statusCode: status);

    internal static Task WriteErrorAsync(HttpContext http, int status, string code, string message)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(Body(code, message), JsonSerializerOptions.Web, http.RequestAborted);
    }
}

/// <summary>The body of POST /payments/{id}/name: the index of ING's option, 0 or 1.</summary>
internal sealed record NameChoice(int? Option);
