using Microsoft.EntityFrameworkCore;
using OpenBudget.Models;

namespace OpenBudget.Services;

public partial class BudgetDbContext
{
    /// <summary>
    /// Read-side access control: one global filter per scoped entity, so every query — including
    /// navigation includes and aggregates — only sees what <see cref="Scope"/> allows.
    /// </summary>
    private void ConfigureAccessFilters(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProjectShare>()
            .HasOne(s => s.Project).WithMany(p => p.Shares).HasForeignKey(s => s.ProjectId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ProjectShare>()
            .HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<ProjectShare>().HasIndex(s => new { s.ProjectId, s.UserId }).IsUnique();
        modelBuilder.Entity<ProjectShare>().Property(s => s.Role).HasConversion<int>();
        // The column stays nullable: a project whose user was removed keeps its data but has no owner.
        modelBuilder.Entity<Project>().Property(p => p.OwnerUserId).IsRequired(false);
        modelBuilder.Entity<Project>().HasIndex(p => p.OwnerUserId);
        modelBuilder.Entity<Project>().HasIndex(p => p.OwnerUserId, "IX_projects_OwnerUserId_Default")
            .IsUnique().HasFilter("IsDefaultForNewAccounts = 1");

        // Projects and everything hanging off them.
        modelBuilder.Entity<Project>().HasQueryFilter(p => ScopeUnrestricted || ScopeVisibleProjectIds.Contains(p.Id));
        modelBuilder.Entity<ProjectShare>().HasQueryFilter(s =>
            ScopeUnrestricted || ScopeOwnedProjectIds.Contains(s.ProjectId) || s.UserId == ScopeUserId);
        modelBuilder.Entity<ProjectCategoryAssignment>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleProjectIds.Contains(e.ProjectId));
        modelBuilder.Entity<ProjectTrackingItem>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleProjectIds.Contains(e.ProjectId));
        modelBuilder.Entity<CategoryTypeAssignment>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleProjectIds.Contains(e.ProjectId));
        modelBuilder.Entity<ProjectAccountAssignment>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleProjectIds.Contains(e.ProjectId));
        modelBuilder.Entity<Budget>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleProjectIds.Contains(e.ProjectId));
        modelBuilder.Entity<CategoryRule>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleProjectIds.Contains(e.ProjectId));
        modelBuilder.Entity<MonthlyBudgetEntry>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleProjectIds.Contains(e.Budget.ProjectId));
        modelBuilder.Entity<BudgetContributionSplit>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleProjectIds.Contains(e.Budget.ProjectId));

        // The user's own data, and the category tree (names/hierarchy) of the owner of every visible project.
        modelBuilder.Entity<UserDataState>().HasQueryFilter(s => ScopeUnrestricted || s.UserId == ScopeUserId);
        modelBuilder.Entity<Category>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleOwnerIds.Contains(e.OwnerUserId));
        modelBuilder.Entity<CategoryGroup>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleOwnerIds.Contains(e.OwnerUserId));
        modelBuilder.Entity<AccountGroup>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleOwnerIds.Contains(e.OwnerUserId));
        modelBuilder.Entity<RemovedImportItem>().HasQueryFilter(e => ScopeUnrestricted || e.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<RemovedImportItem>().HasIndex(e => new { e.OwnerUserId, e.Kind, e.ItemId }).IsUnique();

        // Accounts and what hangs off them: all of an owned source, otherwise ONLY the accounts
        // assigned to a project shared with the user.
        modelBuilder.Entity<Account>().HasQueryFilter(a =>
            ScopeUnrestricted || a.OwnerUserId == ScopeUserId || ScopeSharedAccountIds.Contains(a.Id));
        modelBuilder.Entity<Transaction>().HasQueryFilter(t =>
            ScopeUnrestricted || t.OwnerUserId == ScopeUserId
            || (t.AccountId.HasValue && ScopeSharedAccountIds.Contains(t.AccountId.Value)));
        modelBuilder.Entity<Holding>().HasQueryFilter(h =>
            ScopeUnrestricted || h.OwnerUserId == ScopeUserId || ScopeSharedAccountIds.Contains(h.AccountId));
        modelBuilder.Entity<CancelledReservation>().HasQueryFilter(r =>
            ScopeUnrestricted || r.OwnerUserId == ScopeUserId || ScopeSharedAccountIds.Contains(r.AccountId));
        modelBuilder.Entity<ScheduledPayment>().HasQueryFilter(p =>
            ScopeUnrestricted || p.OwnerUserId == ScopeUserId || ScopeSharedAccountIds.Contains(p.AccountId));
        modelBuilder.Entity<PortfolioChartPoint>().HasQueryFilter(p =>
            ScopeUnrestricted || p.OwnerUserId == ScopeUserId || ScopeSharedAccountIds.Contains(p.AccountId));
        modelBuilder.Entity<PpPortfolioLink>().HasQueryFilter(l =>
            ScopeUnrestricted || l.OwnerUserId == ScopeUserId || ScopeSharedAccountIds.Contains(l.AccountId));

        // Bank logins are strictly personal. Statements follow their account (shared viewers may read them); account-less ones are owner-only.
        modelBuilder.Entity<BankLogin>().HasQueryFilter(b => ScopeUnrestricted || b.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<BackgroundSyncRun>().HasQueryFilter(r => ScopeUnrestricted || r.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<CloudFileLink>().HasQueryFilter(f => ScopeUnrestricted || f.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<BankLoginAccount>().HasQueryFilter(a => ScopeUnrestricted || a.BankLogin.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<BankStatement>().HasQueryFilter(s =>
            ScopeUnrestricted || s.OwnerUserId == ScopeUserId
            || (s.AccountId.HasValue && (ScopeSharedAccountIds.Contains(s.AccountId.Value))));
        // Orders and charges of an order source are personal, like the login they came from.
        // Receipts (mailbox, receipt and order sources) are personal, like the item memory and the receipt settings.
        modelBuilder.Entity<ReceiptInvoice>().HasQueryFilter(r => ScopeUnrestricted || r.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<ReceiptItem>().HasQueryFilter(i => ScopeUnrestricted || i.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<ItemCategoryMemory>().HasQueryFilter(m => ScopeUnrestricted || m.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<ReceiptSettings>().HasQueryFilter(s => ScopeUnrestricted || s.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<ProjectReceiptCategory>().HasQueryFilter(c => ScopeUnrestricted || c.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<ProjectReceiptSource>().HasQueryFilter(c => ScopeUnrestricted || c.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<ReceiptSourceAccount>().HasQueryFilter(c => ScopeUnrestricted || c.OwnerUserId == ScopeUserId);
        // Read marks, dismissed recurring series and the order of the project list are personal.
        modelBuilder.Entity<UserProjectOrder>().HasQueryFilter(o => ScopeUnrestricted || o.UserId == ScopeUserId);
        modelBuilder.Entity<StatementRead>().HasQueryFilter(r => ScopeUnrestricted || r.UserId == ScopeUserId);
        modelBuilder.Entity<RecurringDismissal>().HasQueryFilter(d => ScopeUnrestricted || d.OwnerUserId == ScopeUserId);
        // API tokens are personal: a user lists and revokes only their own (writes: the OwnerUserId default rule).
        modelBuilder.Entity<ApiToken>().HasQueryFilter(t => ScopeUnrestricted || t.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<ApiToken>().HasIndex(t => t.TokenHash).IsUnique();
        modelBuilder.Entity<ApiToken>().HasIndex(t => t.OwnerUserId);
        modelBuilder.Entity<ApiToken>().HasOne<AppUser>().WithMany().HasForeignKey(t => t.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
        // Linked single sign-on accounts are personal too; one provider account links to at most one user.
        modelBuilder.Entity<ExternalLogin>().HasQueryFilter(l => ScopeUnrestricted || l.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<ExternalLogin>().HasIndex(l => new { l.Provider, l.TenantId, l.ObjectId }).IsUnique();
        modelBuilder.Entity<ExternalLogin>().HasIndex(l => l.OwnerUserId);
        modelBuilder.Entity<ExternalLogin>().HasOne<AppUser>().WithMany().HasForeignKey(l => l.OwnerUserId).OnDelete(DeleteBehavior.Cascade);

        // Payments are strictly personal. No foreign keys: the ids must stay used, whatever is deleted.
        modelBuilder.Entity<Payment>().HasQueryFilter(p => ScopeUnrestricted || p.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<Payment>().Property(p => p.State).HasConversion<int>();
        modelBuilder.Entity<Payment>().HasIndex(p => p.OwnerUserId);
        modelBuilder.Entity<Payment>().HasIndex(p => p.Reference).IsUnique();
        // Only one open payment with the same details: the key is cleared when it ends (see PaymentState).
        modelBuilder.Entity<Payment>().HasIndex(p => p.DuplicateKey).IsUnique().HasFilter("State <= 7");

        // Invoices to pay follow their account, like its scheduled payments. Writes go through InvoiceStore only.
        modelBuilder.Entity<OpenInvoice>().HasQueryFilter(i =>
            ScopeUnrestricted || i.OwnerUserId == ScopeUserId || ScopeSharedAccountIds.Contains(i.AccountId));
        modelBuilder.Entity<OpenInvoice>().Property(i => i.State).HasConversion<int>();
        modelBuilder.Entity<OpenInvoice>().HasIndex(i => new { i.AccountId, i.Fingerprint }).IsUnique();
        modelBuilder.Entity<OpenInvoice>().HasIndex(i => i.Fingerprint);
        modelBuilder.Entity<OpenInvoice>().HasOne<Account>().WithMany().HasForeignKey(i => i.AccountId).OnDelete(DeleteBehavior.Cascade);
        // A document of a booking follows the booking's account, and goes with the booking or the account. A booking has
        // each document once; one document may belong to several bookings.
        modelBuilder.Entity<TransactionDocument>().HasQueryFilter(d =>
            ScopeUnrestricted || d.OwnerUserId == ScopeUserId || ScopeSharedAccountIds.Contains(d.AccountId));
        modelBuilder.Entity<TransactionDocument>().HasIndex(d => new { d.TransactionId, d.Fingerprint }).IsUnique();
        modelBuilder.Entity<TransactionDocument>().HasIndex(d => d.AccountId);
        modelBuilder.Entity<TransactionDocument>().HasOne<Transaction>().WithMany().HasForeignKey(d => d.TransactionId).OnDelete(DeleteBehavior.Cascade);
        modelBuilder.Entity<TransactionDocument>().HasOne<Account>().WithMany().HasForeignKey(d => d.AccountId).OnDelete(DeleteBehavior.Cascade);

        // PortfolioPerformance data feeds the project-scoped rebalance view, so it follows the
        // visibility of its owner's data; the owner-only mapping/tax pages are guarded separately.
        modelBuilder.Entity<SecurityTaxonomy>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleOwnerIds.Contains(e.OwnerUserId));
        modelBuilder.Entity<PpSecurity>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleOwnerIds.Contains(e.OwnerUserId));
        modelBuilder.Entity<PpPortfolio>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleOwnerIds.Contains(e.OwnerUserId));
        modelBuilder.Entity<PpPortfolioSetting>().HasQueryFilter(e => ScopeUnrestricted || e.OwnerUserId == ScopeUserId);
        modelBuilder.Entity<PpLot>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleOwnerIds.Contains(e.OwnerUserId));
        modelBuilder.Entity<SecurityTaxSetting>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleOwnerIds.Contains(e.OwnerUserId));
        modelBuilder.Entity<PpSecurityLink>().HasQueryFilter(e => ScopeUnrestricted || ScopeVisibleOwnerIds.Contains(e.OwnerUserId));
    }

    // ---- Write-side access control ----

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        if (Scope != null)
            throw new InvalidOperationException("User-scoped contexts must be saved with SaveChangesAsync (write checks may query).");
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (Scope != null) await EnforceWriteAccessAsync(Scope, cancellationToken);
        var touched = _followingZeros ? [] : TouchedBookings();
        var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (touched.Count > 0)
        {
            // Zero-amount companions of new or recategorized bookings take their category along.
            _followingZeros = true;
            try
            {
                var accounts = touched.Select(t => t.AccountId).Distinct().ToList();
                if (await ZeroCompanions.FollowAsync(this, accounts, touched.Min(t => t.Timestamp), touched.Max(t => t.Timestamp), cancellationToken) > 0)
                    saved += await SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            }
            finally { _followingZeros = false; }
        }
        return saved;
    }

    private bool _followingZeros;

    /// <summary>Bookings this save adds or recategorizes (account, timestamp): their zero-amount companions may follow.</summary>
    private List<(long AccountId, long Timestamp)> TouchedBookings() =>
        ChangeTracker.Entries<Transaction>()
            .Where(e => e.Entity.AccountId != null
                && (e.State == EntityState.Added
                    || (e.State == EntityState.Modified && e.Entity.Amount != 0 && e.Property(t => t.CategoryId).IsModified)))
            .Select(e => (e.Entity.AccountId!.Value, e.Entity.Timestamp))
            .ToList();

    /// <summary>
    /// Refuses any pending change the scope's role doesn't allow. Rules:
    /// <list type="bullet">
    /// <item>budgets, budget entries/splits, category assignments, tracking items, income/expense
    /// types, project name/description: Editor or Owner of the project;</item>
    /// <item>account assignments, shares, parent, delete, creating projects: project Owner
    /// ;</item>
    /// <item>a transaction's category, note, check mark and new marker (and nothing else of it): the owner or an
    /// Editor of a project the account is in;</item>
    /// <item>a user's own project-list order: that user, for projects they can see;</item>
    /// <item>everything imported or configured per user: that user.</item>
    /// </list>
    /// </summary>
    private async Task EnforceWriteAccessAsync(AccessScope scope, CancellationToken ct)
    {
        var budgetEntries = new List<int>();
        var loginAccountLogins = new List<int>();
        var readStatements = new List<long>();
        var editedTransactions = new List<(string OwnerUserId, long? AccountId)>();

        foreach (var entry in ChangeTracker.Entries().ToList())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;

            switch (entry.Entity)
            {
                case ProjectShare share:
                    scope.RequireRole(share.ProjectId, ProjectRole.Owner);
                    break;

                case Project project:
                    EnforceProjectWrite(scope, entry, project);
                    break;

                case ProjectAccountAssignment a:
                    scope.RequireRole(a.ProjectId, ProjectRole.Owner);
                    break;

                case ProjectCategoryAssignment a:
                    scope.RequireRole(a.ProjectId, ProjectRole.Editor);
                    break;
                case ProjectTrackingItem a:
                    scope.RequireRole(a.ProjectId, ProjectRole.Editor);
                    break;
                case CategoryTypeAssignment a:
                    scope.RequireRole(a.ProjectId, ProjectRole.Editor);
                    break;
                case Budget b:
                    scope.RequireRole(b.ProjectId, ProjectRole.Editor);
                    break;
                case CategoryRule r:
                    // Categorisation rules: editors of the project (like its budgets).
                    scope.RequireRole(r.ProjectId, ProjectRole.Editor);
                    break;

                case MonthlyBudgetEntry e:
                    budgetEntries.Add(e.BudgetId);
                    break;
                case BudgetContributionSplit s:
                    budgetEntries.Add(s.BudgetId);
                    break;

                case UserDataState state:
                    if (!scope.IsAuthenticated || state.UserId != scope.UserId)
                        throw new AccessDeniedException("A user's data state belongs to that user.");
                    break;

                case Transaction transaction:
                    EnforceTransactionWrite(scope, entry, transaction, editedTransactions);
                    break;

                case BankLogin login:
                    EnforceLoginWrite(scope, entry, login);
                    break;
                case BankStatement statement:
                    if (!scope.IsAuthenticated || statement.OwnerUserId != scope.UserId)
                        throw new AccessDeniedException("Statements can only be changed by the login's owner.");
                    break;
                case CloudFileLink link:
                    if (!scope.IsAuthenticated || link.OwnerUserId != scope.UserId)
                        throw new AccessDeniedException("Linked cloud files belong to their user.");
                    break;
                case StatementRead read:
                    if (!scope.IsAuthenticated || read.UserId != scope.UserId)
                        throw new AccessDeniedException("Read marks belong to their user.");
                    readStatements.Add(read.StatementId);
                    break;
                case UserProjectOrder order:
                    if (!scope.IsAuthenticated || order.UserId != scope.UserId)
                        throw new AccessDeniedException("The order of the project list belongs to its user.");
                    if (entry.State != EntityState.Deleted) scope.RequireRole(order.ProjectId, ProjectRole.Viewer);
                    break;
                case BankLoginAccount remote:
                    loginAccountLogins.Add(remote.BankLoginId);
                    break;
                case ReceiptSourceAccount mapping:
                    // The source's owner maps it to an account whose bookings they may edit (removing always works).
                    if (!scope.IsAuthenticated || mapping.OwnerUserId != scope.UserId)
                        throw new AccessDeniedException("A receipt source belongs to its user.");
                    break;
                case CancelledReservation reservation:
                    // Dismissing is reviewing: whoever may edit the account's bookings.
                    if (entry.State != EntityState.Deleted || !scope.CanEditTransactionsOf(reservation.OwnerUserId, reservation.AccountId))
                        throw new AccessDeniedException("Not allowed to dismiss this.");
                    break;
                case OpenInvoice:
                    throw new AccessDeniedException("Invoices are changed through the invoice store only.");
                case TransactionDocument:
                    throw new AccessDeniedException("Documents of bookings are changed through the invoice store and BookingDocuments only.");
                case FinTsBankSetting:
                    if (!scope.IsAdmin) throw new AccessDeniedException("Only an admin can change the background setting of a bank.");
                    break;

                default:
                    // Imported and per-user rows (accounts, transactions, mappings, ...) carry their owner.
                    if (entry.Metadata.FindProperty("OwnerUserId") != null)
                        scope.RequireOwner((string?)entry.Property("OwnerUserId").CurrentValue);
                    else if (entry.Entity is AppUser)
                        throw new AccessDeniedException("Users are managed through the CLI only.");
                    break;
            }
        }

        // Edits of user-owned transaction fields additionally require an account the user can see (looked up through
        // the filtered set); an account the user cannot see counts as read-only.
        if (editedTransactions.Count > 0)
        {
            var accountIds = editedTransactions.Where(e => e.AccountId.HasValue).Select(e => e.AccountId!.Value).Distinct().ToList();
            var providers = await Set<Account>().AsNoTracking().Where(a => accountIds.Contains(a.Id)).Select(a => new { a.Id, a.Provider }).ToDictionaryAsync(a => a.Id, a => a.Provider, ct);
            foreach (var (ownerId, accountId) in editedTransactions)
            {
                string? provider = accountId is { } id && providers.TryGetValue(id, out var p) ? p : null;
                var block = TransactionEditRules.Check(scope, ownerId, accountId, provider);
                if (block == EditBlock.NoPermission)
                    throw new AccessDeniedException("Not allowed to edit these transactions.");
            }
        }

        // A read mark needs a statement the user can see (looked up through the filtered set).
        if (readStatements.Count > 0)
        {
            var ids = readStatements.Distinct().ToList();
            var visible = await Set<BankStatement>().AsNoTracking().CountAsync(s => ids.Contains(s.Id), ct);
            if (visible != ids.Count) throw new AccessDeniedException("Statement not found.");
        }

        // Remote accounts belong to a login; only that login's owner may touch them. The login is
        // resolved through the (owner-filtered) set, so someone else's login is simply not found.
        var loginIds = loginAccountLogins.Distinct().ToList();
        if (loginIds.Count > 0)
        {
            var visible = await Set<BankLogin>().AsNoTracking().Where(l => loginIds.Contains(l.Id)).Select(l => l.Id).ToListAsync(ct);
            foreach (var id in loginIds)
            {
                var pending = ChangeTracker.Entries<BankLogin>().Any(e => e.State == EntityState.Added && e.Entity.Id == id);
                if (!visible.Contains(id) && !pending)
                    throw new AccessDeniedException($"Bank login {id} is not accessible.");
            }
        }

        // Budget children: resolve the owning project through the (filtered) Budgets set, so a
        // budget outside the scope is refused just like a read-only one.
        var budgetIds = budgetEntries.Distinct().ToList();
        if (budgetIds.Count > 0)
        {
            var projectByBudget = await Set<Budget>().AsNoTracking()
                .Where(b => budgetIds.Contains(b.Id))
                .Select(b => new { b.Id, b.ProjectId })
                .ToDictionaryAsync(b => b.Id, b => b.ProjectId, ct);
            foreach (var id in budgetIds)
            {
                if (!projectByBudget.TryGetValue(id, out var projectId))
                {
                    // Not found in scope. A budget added in this same save is pending, not loaded.
                    var pending = ChangeTracker.Entries<Budget>().Any(e => e.State == EntityState.Added && e.Entity.Id == id);
                    if (pending) continue;
                    throw new AccessDeniedException($"Budget {id} is not accessible.");
                }
                scope.RequireRole(projectId, ProjectRole.Editor);
            }
        }
    }

    /// <summary>
    /// Changing only user-owned fields (category, note, check mark, new marker) of an existing transaction is allowed to
    /// the owner and to editors of a project the account is assigned to (provider rule: see the caller);
    /// everything else on a transaction is refused for a changed bank field, and creating or deleting is the owner's alone
    /// (except split parts, see <see cref="TransactionEditRules.IsOwnSplitPart"/>, which follow the edit rights, and whose
    /// amount and item text a new split may update).
    /// </summary>
    private static void EnforceTransactionWrite(
        AccessScope scope, Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry, Transaction transaction,
        List<(string OwnerUserId, long? AccountId)> edited)
    {
        var onlyEditable = entry.State == EntityState.Modified
            && entry.Properties.Where(p => p.IsModified).All(p => TransactionEditRules.EditableProperties.Contains(p.Metadata.Name));
        if (!onlyEditable && entry.State is EntityState.Added or EntityState.Deleted && TransactionEditRules.IsOwnSplitPart(transaction))
            onlyEditable = true;
        // A split part the app created may also have its amount and item text updated when the booking is split again.
        if (!onlyEditable && entry.State == EntityState.Modified && TransactionEditRules.IsOwnSplitPart(transaction)
            && entry.Properties.Where(p => p.IsModified).All(p => TransactionEditRules.EditableProperties.Contains(p.Metadata.Name)
                || p.Metadata.Name is nameof(Transaction.Amount) or nameof(Transaction.OrderItems)))
            onlyEditable = true;
        if (!onlyEditable)
        {
            // Bank fields (amount, date, payee, purpose, ...) are never edited through a user's context; only the
            // import and the connectors (system contexts) write them. Creating/deleting rows stays the owner's.
            if (entry.State == EntityState.Modified)
                throw new AccessDeniedException("The bank's fields of a transaction cannot be changed.");
            scope.RequireOwner(transaction.OwnerUserId);
            return;
        }
        if (!scope.CanEditTransactionsOf(transaction.OwnerUserId, transaction.AccountId))
            throw new AccessDeniedException("Not allowed to edit these transactions.");
        edited.Add((transaction.OwnerUserId, transaction.AccountId));
    }

    private static void EnforceProjectWrite(AccessScope scope, Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry, Project project)
    {
        if (entry.State == EntityState.Added)
        {
            if (!scope.IsAuthenticated || project.OwnerUserId != scope.UserId)
                throw new AccessDeniedException("A new project must be owned by the creating user.");
            if (project.ParentProjectId is { } parent) scope.RequireRole(parent, ProjectRole.Owner);
            return;
        }

        if (entry.State == EntityState.Deleted)
        {
            scope.RequireRole(project.Id, ProjectRole.Owner);
            return;
        }

        // Modified: editors may rename / re-describe; everything else (parent, order, owner) is owner-only.
        var changed = entry.Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name).ToList();
        var editorOnly = changed.TrueForAll(n => n is nameof(Project.Name) or nameof(Project.Description));
        scope.RequireRole(project.Id, editorOnly ? ProjectRole.Editor : ProjectRole.Owner);
        if (changed.Contains(nameof(Project.OwnerUserId), StringComparer.Ordinal))
            throw new AccessDeniedException("Project ownership cannot be changed here.");
        if (changed.Contains(nameof(Project.ParentProjectId), StringComparer.Ordinal) && project.ParentProjectId is { } newParent)
            scope.RequireRole(newParent, ProjectRole.Owner);
    }

    private static void EnforceLoginWrite(AccessScope scope, Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry, BankLogin login)
    {
        if (!scope.IsAuthenticated || login.OwnerUserId != scope.UserId)
            throw new AccessDeniedException("Bank logins can only be changed by their owner.");
        if (entry.State == EntityState.Modified && entry.Property(nameof(BankLogin.OwnerUserId)).IsModified
            && !string.Equals((string?)entry.Property(nameof(BankLogin.OwnerUserId)).OriginalValue, scope.UserId, StringComparison.Ordinal))
            throw new AccessDeniedException("Bank login ownership cannot be changed.");
    }

}
