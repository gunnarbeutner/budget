using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace OpenBudget.Models;

/// <summary>
/// The PDF of an invoice that a booking paid (Paperwork's <see cref="OpenInvoice"/>): a Seafile library and the path in it.
/// It stays after the invoice is deleted. A booking has at most one, and an invoice links at most one booking. It follows
/// the booking's account, like the account's scheduled payments, and goes with the booking or the account. Written only
/// through <see cref="OpenBudget.Payments.InvoiceStore"/>.
/// </summary>
[Table("transaction_documents")]
public class TransactionDocument
{
    [Key]
    public long Id { get; set; }

    public long TransactionId { get; set; }

    public long AccountId { get; set; }

    /// <summary>The account's owner (AppUser.Id): the read filter follows the account.</summary>
    [Required]
    [MaxLength(450)]
    public string OwnerUserId { get; set; } = string.Empty;

    /// <summary>The invoice PDF's SHA-256 (<see cref="OpenInvoice.Fingerprint"/>).</summary>
    [Required]
    [MaxLength(64)]
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>Encrypted JSON (<see cref="OpenBudget.Payments.InvoiceFile"/>).</summary>
    [Required]
    public string EncryptedFile { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
}
