using System.ComponentModel;
using System.Globalization;
using Blazing.Mvvm.ComponentModel;
using Clypse.Core.Base;
using Clypse.Core.Enums;
using Clypse.Core.Extensions;
using Clypse.Core.Secrets;
using Clypse.Portal.Application.Services.Interfaces;
using Clypse.Portal.Application.Text;
using Clypse.Portal.Models.Vaults;
using Devoctomy.Blazwiz.UI.Sync.ViewModels;
using Devoctomy.Blazwiz.UI.Text.Interfaces;
using Microsoft.Extensions.Localization;

namespace Clypse.Portal.Application.ViewModels;

/// <summary>
/// ViewModel for the secret editor: a new secret of a chosen kind, or a copy of one of the open vault's secrets. Its
/// fields come from the secret's type (<see cref="SecretFieldAttribute"/>), and their values are edited in a copy of the
/// secret's data, so nothing changes until it is saved. Any secret's kind can be changed, back and forth: the values of
/// fields the new kind does not show are kept, and come back when a kind that has them is picked again. Other
/// (<see cref="SecretType.None"/>) hides nothing: it shows every value the secret holds, including those of a kind since
/// removed, which is read as Other. A saved secret's past versions are in <see cref="History"/>: one picked there is
/// shown read only, in place of the secret, until the user goes back to the current version or restores it.
/// </summary>
public partial class SecretEditorViewModel : ViewModelBase, IFileHistoryHost
{
    /// <summary>
    /// The kinds of secret, in the order they are offered.
    /// </summary>
    public static readonly IReadOnlyList<SecretType> SecretTypes = [SecretType.Web, SecretType.Aws, SecretType.None];

    /// <summary>
    /// How long typing in a password field must pause before the password is checked against the list of weak known
    /// passwords. The first check loads the list, which takes a while, so it is not done on every key press.
    /// </summary>
    public static readonly TimeSpan KnownPasswordCheckDelay = TimeSpan.FromMilliseconds(500);

    // Each kind's fields, in order, and every field of any kind: a secret keeps the values of them all.
    private static readonly Dictionary<SecretType, IReadOnlyList<SecretField>> FieldsByType =
        SecretTypes.ToDictionary(t => t, ReadFields);

    private static readonly IReadOnlyList<SecretField> AllFields =
        FieldsByType.Values.SelectMany(f => f).DistinctBy(f => f.Name).ToList();

    // The values clypse keeps about a secret, which are never edited or shown as fields.
    private static readonly HashSet<string> RecordKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(Secret.Id),
        nameof(Secret.CreatedAt),
        nameof(Secret.LastUpdatedAt),
        nameof(Secret.SecretType),
        nameof(WebSecret.PasswordUpdatedAt),
    };

    private readonly IVaultSession session;
    private readonly IPasswordStrengthService strengthService;
    private readonly IErrorText errorText;
    private readonly ISecretCopyService copyService;
    private readonly TimeProvider timeProvider;
    private readonly IVaultReportService reportService;
    private readonly IStringLocalizer<ClypseText> text;
    private readonly Dictionary<string, string> values = [];
    private readonly Dictionary<string, PasswordStrength> strengths = [];
    private readonly Dictionary<string, CancellationTokenSource> knownPasswordChecks = [];
    private readonly HashSet<string> revealed = [];

    private Secret? original;
    private Secret? shownVersion;
    private SecretType secretType = SecretType.Web;
    private IReadOnlyList<SecretField> fields = [];
    private IReadOnlyList<SecretField> shownFields = [];
    private bool isWorking;
    private bool isConfirmingDelete;
    private bool isTypeMenuOpen;
    private string? error;
    private string? generatingFor;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecretEditorViewModel"/> class.
    /// </summary>
    /// <param name="session">The open vault, which saves and deletes the secret.</param>
    /// <param name="strengthService">Estimates passwords' strength.</param>
    /// <param name="errorText">Describes errors.</param>
    /// <param name="copyService">Copies fields to the clipboard.</param>
    /// <param name="timeProvider">Times the pause before a password is checked against the known passwords.</param>
    /// <param name="reportService">Says what the vault's report found about the secret's password and user name.</param>
    /// <param name="text">Clypse's text.</param>
    /// <param name="history">The secret's past versions.</param>
    public SecretEditorViewModel(
        IVaultSession session,
        IPasswordStrengthService strengthService,
        IErrorText errorText,
        ISecretCopyService copyService,
        TimeProvider timeProvider,
        IVaultReportService reportService,
        IStringLocalizer<ClypseText> text,
        FileHistoryViewModel history)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.strengthService = strengthService ?? throw new ArgumentNullException(nameof(strengthService));
        this.errorText = errorText ?? throw new ArgumentNullException(nameof(errorText));
        this.copyService = copyService ?? throw new ArgumentNullException(nameof(copyService));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        this.reportService = reportService ?? throw new ArgumentNullException(nameof(reportService));
        this.text = text ?? throw new ArgumentNullException(nameof(text));
        History = history ?? throw new ArgumentNullException(nameof(history));
        Fields = FieldsOf(SecretType.Web);
        this.reportService.Changed += OnReportChanged;
        History.PropertyChanged += OnHistoryChanged;
        History.ShownChanged += OnShownVersionChanged;
    }

    /// <summary>
    /// Gets the secret's past versions: the History dropdown, and the bar above a past version shown.
    /// </summary>
    public FileHistoryViewModel History { get; }

    /// <summary>
    /// Gets a value indicating whether a past version of the secret is shown, read only, in place of the current one.
    /// </summary>
    public bool IsViewingVersion => History.IsViewingVersion && shownVersion != null;

    /// <inheritdoc/>
    /// <remarks>A changed kind, or any changed value, shown or not.</remarks>
    public bool HasUnsavedChanges => original != null
        && (secretType != original.SecretType
            || values.Keys.Union(original.Data.Keys.Where(k => !RecordKeys.Contains(k)))
                .Any(k => !string.Equals(values.GetValueOrDefault(k) ?? string.Empty, original.GetData(k) ?? string.Empty, StringComparison.Ordinal)));

    /// <summary>
    /// Gets a value indicating whether the secret is new.
    /// </summary>
    public bool IsNew => original == null;

    /// <summary>
    /// Gets the secret's kind: the past version's while one is shown.
    /// </summary>
    public SecretType SecretType
    {
        get => IsViewingVersion ? shownVersion!.SecretType : secretType;
        private set => SetProperty(ref secretType, value);
    }

    /// <summary>
    /// Gets the fields of the secret's kind, in order: the past version's while one is shown. Other's are its own and
    /// every other value the secret holds.
    /// </summary>
    public IReadOnlyList<SecretField> Fields
    {
        get => IsViewingVersion ? shownFields : fields;
        private set => SetProperty(ref fields, value);
    }

    /// <summary>
    /// Gets a value indicating whether the list of kinds to pick from is open.
    /// </summary>
    public bool IsTypeMenuOpen
    {
        get => isTypeMenuOpen;
        private set => SetProperty(ref isTypeMenuOpen, value);
    }

    /// <summary>
    /// Gets a value indicating whether the secret's kind can be changed now: not while a past version is shown, or
    /// while the secret is being saved or deleted.
    /// </summary>
    public bool CanChangeType => !IsViewingVersion && !IsWorking;

    /// <summary>
    /// Gets when the secret shown was last saved (UTC): the past version's time while one is shown, or null if it is
    /// new.
    /// </summary>
    public DateTime? LastUpdatedAt => (IsViewingVersion ? shownVersion : original) is { } shown
        ? DateTime.SpecifyKind(shown.LastUpdatedAt, DateTimeKind.Utc)
        : null;

    /// <summary>
    /// Gets a value indicating whether the secret is being saved or deleted.
    /// </summary>
    public bool IsWorking
    {
        get => isWorking;
        private set => SetProperty(ref isWorking, value);
    }

    /// <summary>
    /// Gets a value indicating whether the editor is asking to confirm deleting the secret.
    /// </summary>
    public bool IsConfirmingDelete
    {
        get => isConfirmingDelete;
        private set => SetProperty(ref isConfirmingDelete, value);
    }

    /// <summary>
    /// Gets why the secret was not saved or deleted, or null.
    /// </summary>
    public string? Error
    {
        get => error;
        private set => SetProperty(ref error, value);
    }

    /// <summary>
    /// Gets the field the password generator is open for, or null if it is closed.
    /// </summary>
    public string? GeneratingFor
    {
        get => generatingFor;
        private set => SetProperty(ref generatingFor, value);
    }

    /// <summary>
    /// Starts editing: a copy of one of the open vault's secrets, or a new secret.
    /// </summary>
    /// <param name="secretId">The secret's id, or null for a new secret.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task LoadAsync(string? secretId)
    {
        foreach (var check in knownPasswordChecks.Values)
        {
            check.Cancel();
        }

        knownPasswordChecks.Clear();
        values.Clear();
        strengths.Clear();
        revealed.Clear();
        Error = null;
        IsConfirmingDelete = false;
        IsTypeMenuOpen = false;
        GeneratingFor = null;

        // A past version of another secret shown is dropped: nothing decrypted is kept.
        original = null;
        shownVersion = null;
        History.BackToCurrent();
        original = secretId == null ? null : session.Secrets.FirstOrDefault(s => s.Id == secretId);
        OnPropertyChanged(nameof(IsNew));
        await ShowOriginalAsync();
        if (original != null && session.Vault is { } vault && session.GetSecretKey(original.Id) is { } key)
        {
            History.SetFile(vault.Id, key, this);
        }
    }

    /// <summary>
    /// Opens the list of kinds to pick from, or closes it.
    /// </summary>
    public void ToggleTypeMenu()
    {
        IsTypeMenuOpen = !IsTypeMenuOpen && CanChangeType;
    }

    /// <summary>
    /// Closes the list of kinds without changing the kind.
    /// </summary>
    public void CloseTypeMenu()
    {
        IsTypeMenuOpen = false;
    }

    /// <summary>
    /// Handles a key pressed in the kind's dropdown: Escape closes the list if it is open.
    /// </summary>
    /// <param name="key">The key, as the browser names it.</param>
    /// <returns>True if the key closed the list.</returns>
    public bool HandleTypeMenuKey(string key)
    {
        if (key != "Escape" || !IsTypeMenuOpen)
        {
            return false;
        }

        CloseTypeMenu();
        return true;
    }

    /// <summary>
    /// Changes the secret's kind, and closes the list of kinds. Nothing is lost: the values of fields the new kind does
    /// not have are kept, saved with the secret, and shown again when a kind that has them is picked.
    /// </summary>
    /// <param name="type">The kind of secret.</param>
    public void SelectType(SecretType type)
    {
        IsTypeMenuOpen = false;
        if (!CanChangeType || type == secretType)
        {
            return;
        }

        SecretType = type;
        Fields = FieldsFor(type, values);
    }

    /// <summary>
    /// Gets a field's value.
    /// </summary>
    /// <param name="field">The field's name.</param>
    /// <returns>The value, or an empty string.</returns>
    public string GetValue(string field) => (IsViewingVersion ? shownVersion!.GetData(field) : values.GetValueOrDefault(field)) ?? string.Empty;

    /// <summary>
    /// Gets what the vault's report found about a field of the secret being edited, worded: e.g. that its password is
    /// used by other secrets, or has not been changed for a while. Only the password and user name have concerns, and
    /// only as they were saved: once the field is changed here, they no longer apply.
    /// </summary>
    /// <param name="field">The field's name.</param>
    /// <returns>The concerns: empty if there are none.</returns>
    public IReadOnlyList<string> GetConcerns(string field)
    {
        var report = reportService.Report;
        if (original == null
            || IsViewingVersion
            || report.VaultId != session.Vault?.Id
            || !string.Equals(GetValue(field), original.GetData(field) ?? string.Empty, StringComparison.Ordinal))
        {
            return [];
        }

        return field switch
        {
            nameof(WebSecret.Password) => PasswordConcerns(report, original.Id),
            nameof(WebSecret.UserName) => ReuseConcerns(report.ReusedUserNames, original.Id, "Secret.Concern.ReusedUserName"),
            _ => [],
        };
    }

    /// <summary>
    /// Sets a field's value, and its strength if it is a password.
    /// </summary>
    /// <param name="field">The field's name.</param>
    /// <param name="value">The value.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task SetValueAsync(string field, string? value)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        if (IsViewingVersion || RecordKeys.Contains(field))
        {
            // A past version cannot be edited, nor can what clypse keeps about the secret.
            return;
        }

        values[field] = value ?? string.Empty;
        if (AllFields.Any(f => f.Name == field && f.FieldType == SecretFieldType.Password))
        {
            await UpdateStrengthAsync(field);
        }
    }

    /// <summary>
    /// Gets a password field's strength.
    /// </summary>
    /// <param name="field">The field's name.</param>
    /// <returns>The strength.</returns>
    public PasswordStrength GetStrength(string field) => strengths.GetValueOrDefault(field) ?? PasswordStrength.None;

    /// <summary>
    /// Words a password field's strength.
    /// </summary>
    /// <param name="field">The field's name.</param>
    /// <returns>The text.</returns>
    public string GetStrengthText(string field) => strengthService.Describe(GetStrength(field));

    /// <summary>
    /// Gets a value indicating whether a password field is shown in plain text.
    /// </summary>
    /// <param name="field">The field's name.</param>
    /// <returns>True if it is shown.</returns>
    public bool IsRevealed(string field) => revealed.Contains(field);

    /// <summary>
    /// Shows a password field in plain text, or hides it again.
    /// </summary>
    /// <param name="field">The field's name.</param>
    public void ToggleReveal(string field)
    {
        if (!revealed.Remove(field))
        {
            revealed.Add(field);
        }
    }

    /// <summary>
    /// Copies a field's value to the clipboard. A secret value is cleared from it again after a while.
    /// </summary>
    /// <param name="field">The field's name.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public Task CopyAsync(string field)
    {
        var isSecret = Fields.FirstOrDefault(f => f.Name == field)?.IsSecretValue ?? false;
        return copyService.CopyAsync(field, GetValue(field), isSecret);
    }

    /// <summary>
    /// Opens the password generator for a field.
    /// </summary>
    /// <param name="field">The field's name.</param>
    public void OpenGenerator(string field)
    {
        GeneratingFor = IsViewingVersion ? null : field;
    }

    /// <summary>
    /// Closes the password generator, putting the password it made in its field (if one was chosen).
    /// </summary>
    /// <param name="password">The password chosen, or null if none was.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    public async Task CloseGeneratorAsync(string? password)
    {
        var field = GeneratingFor;
        GeneratingFor = null;
        if (field != null && password != null)
        {
            revealed.Add(field);
            await SetValueAsync(field, password);
        }
    }

    /// <summary>
    /// Saves the secret to the open vault.
    /// </summary>
    /// <returns>True if it was saved.</returns>
    public async Task<bool> SaveAsync()
    {
        return !IsViewingVersion && await TrySaveAsync() != null;
    }

    /// <inheritdoc/>
    /// <remarks>The editor stays open, showing the secret as saved.</remarks>
    public async Task<bool> SaveChangesAsync()
    {
        var saved = await TrySaveAsync();
        if (saved == null)
        {
            return false;
        }

        original = saved;
        await ShowOriginalAsync();
        return true;
    }

    /// <inheritdoc/>
    public void DiscardChanges()
    {
        _ = ShowOriginalAsync();
    }

    /// <summary>
    /// Asks to confirm deleting the secret, or stops asking.
    /// </summary>
    /// <param name="confirming">True to ask.</param>
    public void ConfirmDelete(bool confirming)
    {
        IsConfirmingDelete = confirming && !IsNew;
    }

    /// <summary>
    /// Deletes the secret from the open vault.
    /// </summary>
    /// <returns>True if it was deleted.</returns>
    public async Task<bool> DeleteAsync()
    {
        if (IsWorking || original == null)
        {
            return false;
        }

        IsWorking = true;
        Error = null;
        try
        {
            await session.DeleteAsync(original.Id);
            return true;
        }
        catch (Exception ex)
        {
            Error = errorText.Describe(ex);
            return false;
        }
        finally
        {
            IsWorking = false;
            IsConfirmingDelete = false;
        }
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            reportService.Changed -= OnReportChanged;
            History.PropertyChanged -= OnHistoryChanged;
            History.ShownChanged -= OnShownVersionChanged;
            History.BackToCurrent();
        }

        base.Dispose(disposing);
    }

    private static Secret Create(SecretType type) => type switch
    {
        SecretType.Web => new WebSecret(),
        SecretType.Aws => new AwsCredentials(),
        _ => new Secret(),
    };

    private static IReadOnlyList<SecretField> FieldsOf(SecretType type) =>
        FieldsByType.TryGetValue(type, out var fields) ? fields : ReadFields(type);

    // A kind's fields for a secret holding the data given. Other shows every value the secret holds besides its own
    // fields, before its tags and comments: those of the other kinds in their order, then any no kind has (a kind since
    // removed) by name.
    private static IReadOnlyList<SecretField> FieldsFor(SecretType type, IEnumerable<KeyValuePair<string, string>> data)
    {
        var own = FieldsOf(type);
        if (type != SecretType.None)
        {
            return own;
        }

        var held = data
            .Where(d => !string.IsNullOrEmpty(d.Value) && !RecordKeys.Contains(d.Key) && own.All(f => f.Name != d.Key))
            .Select(d => d.Key)
            .ToHashSet(StringComparer.Ordinal);
        var known = AllFields.Where(f => held.Contains(f.Name));
        var unknown = held
            .Where(k => AllFields.All(f => f.Name != k))
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(k => new SecretField { Name = k, FieldType = SecretFieldType.SingleLineText, IsSecretValue = true, IsUnknown = true });
        return
        [
            .. own.TakeWhile(f => f.Name != nameof(Secret.Tags)),
            .. known,
            .. unknown,
            .. own.SkipWhile(f => f.Name != nameof(Secret.Tags)),
        ];
    }

    // Values are stored as each kind's field has them: tags tidied, single lines trimmed. Passwords, multi-line text
    // and values no kind defines are kept exactly as entered.
    private static string Normalise(string key, string value) => AllFields.FirstOrDefault(f => f.Name == key)?.FieldType switch
    {
        SecretFieldType.TagList => NormaliseTags(value),
        SecretFieldType.SingleLineText => value.Trim(),
        _ => value,
    };

    private static IReadOnlyList<SecretField> ReadFields(SecretType type)
    {
        var fields = Create(type).GetOrderedSecretFields() ?? [];
        return fields
            .Select(f => new SecretField
            {
                Name = f.Key.Name,
                FieldType = f.Value.FieldType,
                IsRequired = f.Key.GetCustomAttributes(typeof(RequiredDataAttribute), true).Length > 0,
                IsSecretValue = f.Value.IsSecretValue,
            })
            .ToList();
    }

    private static string NormaliseTags(string value) => string.Join(
        ',',
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.CurrentCultureIgnoreCase));

    private async Task<Secret?> TrySaveAsync()
    {
        if (IsWorking)
        {
            return null;
        }

        IsWorking = true;
        Error = null;
        try
        {
            return await session.SaveAsync(Build());
        }
        catch (Exception ex)
        {
            Error = errorText.Describe(ex);
            return null;
        }
        finally
        {
            IsWorking = false;
        }
    }

    // Shows the secret as it is in the vault (or a new one): its kind, its values, and its passwords' strength.
    private async Task ShowOriginalAsync()
    {
        foreach (var check in knownPasswordChecks.Values)
        {
            check.Cancel();
        }

        knownPasswordChecks.Clear();
        values.Clear();
        strengths.Clear();
        IsTypeMenuOpen = false;
        if (original != null)
        {
            foreach (var (key, value) in original.Data.Where(d => !RecordKeys.Contains(d.Key)))
            {
                values[key] = value;
            }
        }

        SecretType = original?.SecretType ?? SecretType.Web;
        Fields = FieldsFor(secretType, values);

        // Every property: each field's value, strength and concerns. Every kind's passwords: the kind can change.
        OnPropertyChanged(string.Empty);
        foreach (var field in AllFields.Where(f => f.FieldType == SecretFieldType.Password))
        {
            await UpdateStrengthAsync(field.Name);
        }

        OnPropertyChanged(string.Empty);
    }

    // The page shows the history's dropdown and bar, so it is shown again whenever they change.
    private void OnHistoryChanged(object? sender, PropertyChangedEventArgs e) => OnPropertyChanged(nameof(History));

    private async void OnShownVersionChanged(object? sender, EventArgs e)
    {
        try
        {
            if (History.SelectedContent is { } content && original != null)
            {
                ShowVersion(original.Id, content.Content);
                return;
            }

            shownVersion = null;
            var current = original == null ? null : session.Secrets.FirstOrDefault(s => s.Id == original.Id);
            if (current != null && !ReferenceEquals(current, original) && !HasUnsavedChanges)
            {
                // Back on the current version, which may have just been restored: shown as the vault has it now.
                original = current;
                await ShowOriginalAsync();
                return;
            }

            OnPropertyChanged(string.Empty);
        }
        catch (Exception)
        {
            // Event handlers must not throw. The editor is left as it is; opening the secret again reads it.
        }
    }

    private void ShowVersion(string id, byte[] content)
    {
        try
        {
            shownVersion = session.ReadSecret(id, content);
            shownFields = FieldsFor(shownVersion.SecretType, shownVersion.Data);
        }
        catch (Exception ex)
        {
            Error = errorText.Describe(ex);
            History.BackToCurrent();
            return;
        }

        GeneratingFor = null;
        IsTypeMenuOpen = false;
        OnPropertyChanged(string.Empty);
    }

    private Secret Build()
    {
        // A copy: the secret in the vault session changes only once it is saved.
        var secret = Create(secretType);
        if (original != null)
        {
            secret.SetAllData(new Dictionary<string, string>(original.Data));

            // A secret of a kind since removed, shown as Other, keeps its stored kind until another is picked.
            if (secretType != original.SecretType || original.GetData(nameof(Secret.SecretType)) == null)
            {
                secret.SecretType = secretType;
            }
        }

        // Every value, not only those shown: one entered under another kind is kept.
        foreach (var (key, value) in values)
        {
            secret.SetData(key, Normalise(key, value));
        }

        return secret;
    }

    /// <summary>
    /// Estimates a password field's strength at once, then checks it against the known passwords once typing has paused
    /// (<see cref="KnownPasswordCheckDelay"/>). Another change to the field before then cancels the check.
    /// </summary>
    private async Task UpdateStrengthAsync(string field)
    {
        if (knownPasswordChecks.Remove(field, out var previous))
        {
            previous.Cancel();
        }

        var password = GetValue(field);
        strengths[field] = await strengthService.EstimateAsync(password);
        if (password.Length > 0)
        {
            var check = new CancellationTokenSource();
            knownPasswordChecks[field] = check;
            _ = CheckKnownPasswordAsync(field, password, check.Token);
        }
    }

    private async Task CheckKnownPasswordAsync(string field, string password, CancellationToken ct)
    {
        try
        {
            await Task.Delay(KnownPasswordCheckDelay, timeProvider, ct);
            var strength = await strengthService.EstimateCheckingKnownPasswordsAsync(password, ct);
            if (!ct.IsCancellationRequested && GetValue(field) == password)
            {
                strengths[field] = strength;

                // Every property: the strength shown for this field (GetStrength, GetStrengthText) has changed.
                OnPropertyChanged(string.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            // The field changed again, or the editor moved on to another secret.
        }
    }

    // How weak the password is, the other secrets using it, and when it was last changed.
    private List<string> PasswordConcerns(VaultReport report, string id)
    {
        var concerns = new List<string>();
        var weak = report.WeakPasswords.FirstOrDefault(w => w.SecretId == id);
        if (weak != null)
        {
            concerns.Add(text[weak.Strength.IsKnownWeak ? "Secret.Concern.KnownWeak" : "Secret.Concern.Weak"]);
        }

        concerns.AddRange(ReuseConcerns(report.ReusedPasswords, id, "Secret.Concern.ReusedPassword"));
        var old = report.OldPasswords.FirstOrDefault(o => o.SecretId == id);
        if (old != null)
        {
            var changed = DateTime.SpecifyKind(old.PasswordUpdatedAt, DateTimeKind.Utc).ToLocalTime().ToString("d", CultureInfo.CurrentCulture);
            concerns.Add(text["Secret.Concern.Old", changed]);
        }

        return concerns;
    }

    // The other secrets sharing the value, by name, e.g. "This password is also used by Forum Account, Old Laptop.".
    // None if they have all gone since the report was made.
    private List<string> ReuseConcerns(IReadOnlyList<VaultReportReuse> reused, string id, string key)
    {
        var others = reused
            .Where(r => r.SecretIds.Contains(id))
            .SelectMany(r => r.SecretIds)
            .Where(other => other != id)
            .Select(other => session.Secrets.FirstOrDefault(s => s.Id == other)?.Name)
            .OfType<string>()
            .ToList();
        return others.Count == 0 ? [] : [text[key, string.Join(text["Secret.Concern.Separator"], others)]];
    }

    // The concerns shown come from the report, so the fields are drawn again when it changes.
    private void OnReportChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(Fields));
}
