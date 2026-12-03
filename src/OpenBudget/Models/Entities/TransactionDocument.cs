using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace OpenBudget.Models;

/// <summary>
/// A document of a booking, such as the PDF of the invoice it paid: a Seafile library and the path in it. Linked when
/// Paperwork's <see cref="OpenInvoice"/> is paid, or by hand. It stays after the invoice is deleted. A booking has each
/// document (by <see cref="Fingerprint"/>) once and may have several; one document may belong to several bookings (a
/// yearly contract paid monthly). It follows the booking's account, like the account's scheduled payments, and goes with
/// the booking or the account. Written only through <see cref="OpenBudget.Payments.InvoiceStore"/> and
/// <see cref="OpenBudget.Payments.BookingDocuments"/>.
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

    /// <summary>The file's SHA-256 in lower-case hex (for an invoice, <see cref="OpenInvoice.Fingerprint"/>).</summary>
    [Required]
    [MaxLength(64)]
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>Encrypted JSON (<see cref="OpenBudget.Payments.InvoiceFile"/>).</summary>
    [Required]
    public string EncryptedFile { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
}
