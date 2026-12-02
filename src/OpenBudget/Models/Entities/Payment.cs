using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace OpenBudget.Models;

/// <summary>A payment's state. Everything before <see cref="Unknown"/> is open and blocks another payment with the same details (an index relies on the order).</summary>
public enum PaymentState
{
    Queued = 0,
    SigningIn = 1,
    Filling = 2,
    Checking = 3,
    Submitting = 4,
    AwaitingApproval = 5,
    NeedsUser = 6,
    Unknown = 7,
    Accepted = 8,
    Failed = 9,
    Cancelled = 10,
}

/// <summary>Whether to approve in the bank's app.</summary>
public enum PaymentApproval
{
    Wait = 0,
    Yes = 1,
    No = 2,
}

public enum PaymentNameCheck
{
    Match = 0,
    Near = 1,
    NoMatch = 2,
    NotPossible = 3,
    Unclear = 4,
}

public enum PaymentReason
{
    SignIn = 0,
    PageChanged = 1,
    AccountMismatch = 2,
    ValueMismatch = 3,
    SummaryMismatch = 4,
    NameCheck = 5,
    Rejected = 6,
    Expired = 7,
    Connection = 8,
    Restarted = 9,
    UserTookOver = 10,
    BankError = 11,

    /// <summary>ING refused the form and showed why next to a field. It was never submitted.</summary>
    Refused = 12,
}

/// <summary>
/// A payment made through the payments API (docs/payments-api.md). The recipient, IBAN, amount and purpose are only
/// stored encrypted, and deleted soon after it ended. The row stays, so its id can never be used again. State changes are
/// conditional updates (see <see cref="OpenBudget.Payments.PaymentStore"/>), never plain saves.
/// </summary>
[Table("payments")]
public class Payment
{
    /// <summary>The client's UUID.</summary>
    [Key]
    public Guid Id { get; set; }

    [Required]
    [MaxLength(450)]
    public string OwnerUserId { get; set; } = string.Empty;

    public long AccountId { get; set; }

    public int BankLoginId { get; set; }

    /// <summary>The details as encrypted JSON (<see cref="OpenBudget.Payments.PaymentDetails"/>); null once deleted.</summary>
    public string? EncryptedDetails { get; set; }

    /// <summary>Keyed hash of all details: recognises a repeated request.</summary>
    [Required]
    [MaxLength(64)]
    public string DetailsHash { get; set; } = string.Empty;

    /// <summary>Keyed hash of owner, IBAN, amount and purpose; null once ended. Unique (the index also covers unknown payments).</summary>
    [MaxLength(64)]
    public string? DuplicateKey { get; set; }

    /// <summary>The end-to-end reference.</summary>
    [Required]
    [MaxLength(35)]
    public string Reference { get; set; } = string.Empty;

    public DateOnly ExecutionDate { get; set; }

    /// <summary>As ING's instant transfer (its checkbox left ticked); otherwise it's unticked.</summary>
    public bool Instant { get; set; }

    public PaymentState State { get; set; }

    /// <summary>
    /// The submit button was clicked or could have been: set right before the click, and before the owner gets control of
    /// the page. Never cleared. From then on, only the bank's or the owner's answer can say that it wasn't sent.
    /// </summary>
    public bool MayBeSubmitted { get; set; }

    public PaymentApproval Approval { get; set; }

    /// <summary>
    /// While signing in: ING waits for the sign-in's approval in its app right now. Not set for a saved session that is
    /// still valid, nor before ING asks; cleared when the sign-in moves on.
    /// </summary>
    public bool SignInApproval { get; set; }

    public PaymentNameCheck? NameCheck { get; set; }

    public PaymentReason? Reason { get; set; }

    /// <summary>
    /// What ING's page said (a refusal next to a field, or an unknown page), encrypted like the details, cut short and
    /// without the payment's details. Only for its owner, never logged; deleted with the details.
    /// </summary>
    public string? EncryptedMessage { get; set; }

    /// <summary>The next date ING suggested when it refused the requested one.</summary>
    public DateOnly? SuggestedDate { get; set; }

    [MaxLength(200)]
    public string? TransferType { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>Hidden a while after it ended (or deleted by its owner before): only the result is left, and the id stays used.</summary>
    public bool Deleted { get; set; }
}
