using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenBudget.Models;

/// <summary>
/// imported account imported into our DB. <see cref="Id"/> is namespaced via
/// <c>RowIds.Namespace(idSpace, rowid)</c> in its owner's id space to avoid collisions between users.
/// </summary>
[Table("accounts")]
public class Account
{
    [Key]
    public long Id { get; set; }

    /// <summary>The owning user (AppUser.Id).</summary>
    [Required]
    [MaxLength(450)]
    public string OwnerUserId { get; set; } = string.Empty;

    [Column("name")]
    public string? Name { get; set; }

    [Column("iban")]
    public string? Iban { get; set; }

    [Column("currency")]
    public string? Currency { get; set; }

    /// <summary>
    /// The account's kind, an <see cref="AccountType"/> value (see <see cref="Kind"/>).
    /// </summary>
    [Column("type")]
    public long? Type { get; set; }

    /// <summary>
    /// 1 if this account aggregates portfolio positions (e.g. brokerage), else 0.
    /// </summary>
    [Column("portfolio")]
    public long? Portfolio { get; set; }

    /// <summary>
    /// Packed balance blob ("11:5203.710000,3:EUR,"). Use <see cref="CurrentBalance"/> to read it.
    /// </summary>
    [Column("balances")]
    public string? Balances { get; set; }

    /// <summary>
    /// What the account is used for (a payment wallet, a broker's cash account): its owner's choice when
    /// <see cref="RoleByUser"/>, else what its connector knows about the account (see <c>AccountDefaults</c>).
    /// </summary>
    [Column("role")]
    public AccountRole Role { get; set; }

    /// <summary>Whether its owner picked <see cref="Role"/>: syncs and data fixes leave it alone then.</summary>
    [Column("role_by_user")]
    public bool RoleByUser { get; set; }

    [Column("sort")]
    public long? Sort { get; set; }

    /// <summary>
    /// The balance the account started with before its first booking (MoneyMoney's "initial balance"), in cents. A balance
    /// computed from bookings adds it.
    /// </summary>
    [Column("initial_balance")]
    public long InitialBalance { get; set; }

    /// <summary>
    /// Source <c>accounts.group_key</c>, mapped to <see cref="AccountGroup.Id"/> via
    /// the same namespacing scheme. Null for orphans; the source app itself anchors every
    /// account under a group in practice.
    /// </summary>
    [Column("group_key")]
    public long? GroupId { get; set; }

    /// <summary>
    /// Who updates this account's transactions (see <see cref="AccountProviders"/>): a bank connector, PortfolioPerformance,
    /// or nobody (<see cref="AccountProviders.Manual"/>, also the accounts a MoneyMoney import creates).
    /// </summary>
    [Column("provider")]
    public string Provider { get; set; } = AccountProviders.Manual;

    /// <summary>
    /// Unix-seconds timestamp of the source's last successful refresh of this account. Null for
    /// manually-maintained accounts (cash, real estate) that never auto-refresh.
    /// </summary>
    [Column("refresh_tsp")]
    public long? RefreshTimestamp { get; set; }

    /// <summary>
    /// When the refresh last read all standing orders, also if there were none. Null: they aren't known. Orders read from
    /// the web banking don't count.
    /// </summary>
    [Column("standing_orders_read_at")]
    public DateTime? StandingOrdersReadAt { get; set; }

    /// <summary>Like <see cref="StandingOrdersReadAt"/>, for scheduled transfers.</summary>
    [Column("scheduled_transfers_read_at")]
    public DateTime? ScheduledTransfersReadAt { get; set; }

    /// <summary>
    /// Last refresh error message from the source app (e.g. login failure, MFA timeout). Null when
    /// the most recent refresh succeeded.
    /// </summary>
    [Column("error")]
    public string? Error { get; set; }

    /// <summary>
    /// Marked closed by its owner in OpenBudget: history stays and counts in reports, but the sidebar hides it by default
    /// and pickers for new bookings leave it out. OpenBudget's own flag; uploads never change it.
    /// </summary>
    [Column("closed")]
    public bool Closed { get; set; }

    /// <summary>The Bootstrap icon its owner picked (see <c>AccountIcons</c>); null = the icon of its <see cref="Type"/>. Set from MoneyMoney's icon by the import; later uploads never change it.</summary>
    [Column("icon")]
    public string? Icon { get; set; }

    /// <summary>The colour (hex) its owner picked for the icon; null = the default text colour. Set from MoneyMoney's icon by the import; later uploads never change it.</summary>
    [Column("color")]
    public string? Color { get; set; }

    /// <summary><see cref="Type"/> as an <see cref="AccountType"/>; null when unset.</summary>
    [NotMapped]
    public AccountType? Kind => (AccountType?)Type;

    /// <summary>Whether the account is a depot (see <see cref="AccountRules.IsDepot"/>).</summary>
    [NotMapped]
    public bool IsDepot => AccountRules.IsDepotAccount(this);

    // Navigation properties
    public ICollection<Transaction> Transactions { get; set; } = new List<Transaction>();
    public ICollection<Holding> Holdings { get; set; } = new List<Holding>();
    public AccountGroup? Group { get; set; }

    /// <summary>
    /// Sum of the market value of this account's holdings (<see cref="Holding.Amount"/>). For a
    /// depot (<see cref="IsDepot"/>) this is the meaningful balance — the packed
    /// <see cref="Balances"/> blob does not reflect securities value. Null when no holdings are
    /// loaded; callers must <c>Include(a =&gt; a.Holdings)</c> first.
    /// </summary>
    [NotMapped]
    public decimal? HoldingsValue =>
        Holdings.Count == 0 ? null : (decimal)Holdings.Sum(s => s.Amount ?? 0);

    /// <summary>
    /// Parses the first numeric amount out of the source's "balances" string ("11:5203.710000,3:EUR,").
    /// Returns null when the column is empty or unparseable.
    /// </summary>
    [NotMapped]
    public decimal? CurrentBalance
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Balances)) return null;
            // Match "<tag>:<number>" pairs and pick the first one with a fractional part —
            // the currency entry shows up as "3:EUR" with no number, which the regex skips.
            var match = Regex.Match(Balances, @"\d+:(?<amount>-?\d+\.\d+)", RegexOptions.ExplicitCapture, TimeSpan.FromSeconds(1));
            if (!match.Success) return null;
            return decimal.TryParse(match.Groups["amount"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value
                : null;
        }
    }

    /// <summary>
    /// <see cref="RefreshTimestamp"/> as UTC <see cref="DateTime"/>, or null when not refreshed.
    /// </summary>
    [NotMapped]
    public DateTime? LastRefreshUtc => RefreshTimestamp.HasValue && RefreshTimestamp.Value > 0
        ? DateTimeOffset.FromUnixTimeSeconds(RefreshTimestamp.Value).UtcDateTime
        : null;

    /// <summary>
    /// Short human label derived from <see cref="Type"/>. Falls back to the raw code.
    /// </summary>
    [NotMapped]
    public string KindLabel => Kind switch
    {
        AccountType.Other => "Other",
        AccountType.Giro => "Giro",
        AccountType.Savings => "Savings",
        AccountType.CreditCard => "Credit card",
        AccountType.Loan => "Loan",
        AccountType.Manual => "Manual",
        AccountType.Cash => "Cash",
        AccountType.Depot => "Portfolio",
        AccountType.Group => "Group",
        null => "—",
        _ => $"Type {Type}"
    };

    /// <summary>
    /// Bootstrap-Icons class name for the account type. Picked to roughly match how
    /// The source app itself signals account kinds in its sidebar.
    /// </summary>
    [NotMapped]
    public string KindIcon => IconForType(Type);

    /// <summary>Bootstrap-Icons class for an account type code.</summary>
    public static string IconForType(long? type) => (AccountType?)type switch
    {
        AccountType.Giro => "bi-bank",
        AccountType.Savings => "bi-piggy-bank",
        AccountType.CreditCard => "bi-credit-card-2-front",
        AccountType.Loan => "bi-cash-stack",
        AccountType.Manual => "bi-pencil-square",
        AccountType.Cash => "bi-cash",
        AccountType.Depot => "bi-graph-up-arrow",
        AccountType.Group => "bi-folder",
        _ => "bi-question-circle"
    };
}
