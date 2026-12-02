using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace OpenBudget.Models;

/// <summary>An invoice's state. Only open ones are listed and expected.</summary>
public enum InvoiceState
{
    Open = 0,
    Paid = 1,
    Dismissed = 2,
}

/// <summary>
/// An invoice to pay, sent by Paperwork through the payments API (docs/payments-api.md). It belongs to the account it
/// will be paid from, and whoever can see that account's transactions sees it (like <see cref="ScheduledPayment"/>).
/// The recipient, IBAN, purpose, invoice number and file are only stored encrypted. Paid and dismissed ones are kept for a
/// year, so the same PDF isn't added again, and then deleted. Written only through
/// <see cref="OpenBudget.Payments.InvoiceStore"/>, which checks the access itself.
/// </summary>
[Table("open_invoices")]
public class OpenInvoice
{
    [Key]
    public long Id { get; set; }

    /// <summary>The PDF's SHA-256 as 64 lower-case hex characters. Unique per account.</summary>
    [Required]
    [MaxLength(64)]
    public string Fingerprint { get; set; } = string.Empty;

    public long AccountId { get; set; }

    /// <summary>The account's owner (AppUser.Id), kept with the account: the read filter follows the account.</summary>
    [Required]
    [MaxLength(450)]
    public string OwnerUserId { get; set; } = string.Empty;

    /// <summary>Who added it; matching looks at what this user can see.</summary>
    [Required]
    [MaxLength(450)]
    public string AddedByUserId { get; set; } = string.Empty;

    /// <summary>Encrypted JSON (<see cref="OpenBudget.Payments.InvoiceDetails"/>).</summary>
    [Required]
    public string EncryptedDetails { get; set; } = string.Empty;

    /// <summary>The amount in cents (positive: what is to be paid).</summary>
    public long Cents { get; set; }

    [MaxLength(10)]
    public string Currency { get; set; } = "EUR";

    public DateOnly? DueDate { get; set; }

    public InvoiceState State { get; set; }

    /// <summary>What it was found paid by: "transaction", "standingOrder", "scheduledTransfer" or "payment".</summary>
    [MaxLength(40)]
    public string? PaidBy { get; set; }

    /// <summary>The date of the booking, order or payment that paid it.</summary>
    public DateOnly? PaidDate { get; set; }

    /// <summary>
    /// The booking that paid it, once found (<see cref="TransactionDocument"/>). Until then a paid invoice with a file is
    /// looked for after each bank sync, for <see cref="OpenBudget.Payments.InvoiceStore.LinkDays"/> days after <see cref="PaidDate"/>.
    /// </summary>
    public long? TransactionId { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>When it was paid or dismissed; it's deleted a year later.</summary>
    public DateTime? ClosedAt { get; set; }
}
