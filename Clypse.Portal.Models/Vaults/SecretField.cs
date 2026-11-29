using Clypse.Core.Enums;

namespace Clypse.Portal.Models.Vaults;

/// <summary>
/// A field of a secret, as the editor shows it: the secret's property and how it is edited.
/// </summary>
public class SecretField
{
    /// <summary>
    /// Gets the property's name, which is also the key of its value in the secret's data.
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// Gets how the field is edited.
    /// </summary>
    public SecretFieldType FieldType { get; init; }

    /// <summary>
    /// Gets a value indicating whether the secret needs a value for it.
    /// </summary>
    public bool IsRequired { get; init; }

    /// <summary>
    /// Gets a value indicating whether the field's value is itself a secret (a password or an access key): hidden until
    /// asked for, and cleared from the clipboard after it is copied.
    /// </summary>
    public bool IsSecretValue { get; init; }

    /// <summary>
    /// Gets a value indicating whether no kind of secret defines the field: a value the secret holds from a kind since
    /// removed. It has no text of its own, so its name is shown as it is stored, and its value is treated as a secret.
    /// </summary>
    public bool IsUnknown { get; init; }
}
