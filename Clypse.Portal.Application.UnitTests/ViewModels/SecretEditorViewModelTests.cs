using Clypse.Core.Enums;
using Clypse.Core.Secrets;
using Clypse.Portal.Application.Exceptions;
using Clypse.Portal.Application.Services.Interfaces;
using Clypse.Portal.Application.Text;
using Clypse.Portal.Application.ViewModels;
using Clypse.Portal.Models.Vaults;
using Devoctomy.Blazwiz.Sync.Connectivity;
using Devoctomy.Blazwiz.Sync.Interfaces;
using Devoctomy.Blazwiz.Testing;
using Devoctomy.Blazwiz.UI.Sync.Text;
using Devoctomy.Blazwiz.UI.Sync.ViewModels;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Clypse.Portal.Application.UnitTests.ViewModels;

public partial class SecretEditorViewModelTests
{
    private static readonly PasswordStrength Strong = new() { Estimation = PasswordComplexityEstimation.Strong, Entropy = 100 };
    private static readonly PasswordStrength KnownWeak = new() { Estimation = PasswordComplexityEstimation.VeryWeak, Entropy = 50, IsKnownWeak = true };

    private readonly FrameworkText text = new(typeof(ClypseText));
    private readonly Mock<IVaultSession> mockSession = new();
    private readonly Mock<IPasswordStrengthService> mockStrength = new();
    private readonly Mock<ISecretCopyService> mockCopy = new();
    private readonly Mock<IVaultReportService> mockReport = new();
    private readonly Mock<ISyncFileHistoryService> mockHistory = new();
    private readonly Vault vault = new() { Id = "v1", IsUnlocked = true };
    private VaultReport report = new() { VaultId = "v1" };
    private readonly FakeTimeProvider time = new();
    private readonly List<Secret> secrets = [];
    private Secret? saved;

    public SecretEditorViewModelTests()
    {
        mockSession.SetupGet(x => x.Secrets).Returns(() => secrets);
        mockSession.SetupGet(x => x.Vault).Returns(vault);
        mockSession.Setup(x => x.GetSecretKey(It.IsAny<string>())).Returns((string id) => SecretKeyOf(id));
        mockHistory.SetupGet(x => x.IsAvailable).Returns(true);
        mockReport.SetupGet(x => x.Report).Returns(() => report);
        mockSession.Setup(x => x.SaveAsync(It.IsAny<Secret>(), It.IsAny<CancellationToken>()))
            .Callback<Secret, CancellationToken>((s, _) => saved = s)
            .ReturnsAsync((Secret s, CancellationToken _) => s);
        mockStrength.Setup(x => x.EstimateAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? p, CancellationToken _) => string.IsNullOrEmpty(p) ? PasswordStrength.None : Strong);
        mockStrength.Setup(x => x.EstimateCheckingKnownPasswordsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? p, CancellationToken _) => p == "password123" ? KnownWeak : Strong);
        mockStrength.Setup(x => x.Describe(It.IsAny<PasswordStrength>())).Returns((PasswordStrength s) => s.Estimation.ToString());
    }

    [Fact]
    public void GivenNullDependencies_WhenConstructing_ThenThrowsArgumentNullException()
    {
        // Arrange
        var t = text.For<ClypseText>();
        var h = CreateHistory();

        // Act & Assert
        Assert.Equal("session", Assert.Throws<ArgumentNullException>(() => new SecretEditorViewModel(null!, mockStrength.Object, text.Errors, mockCopy.Object, time, mockReport.Object, t, h)).ParamName);
        Assert.Equal("strengthService", Assert.Throws<ArgumentNullException>(() => new SecretEditorViewModel(mockSession.Object, null!, text.Errors, mockCopy.Object, time, mockReport.Object, t, h)).ParamName);
        Assert.Equal("errorText", Assert.Throws<ArgumentNullException>(() => new SecretEditorViewModel(mockSession.Object, mockStrength.Object, null!, mockCopy.Object, time, mockReport.Object, t, h)).ParamName);
        Assert.Equal("copyService", Assert.Throws<ArgumentNullException>(() => new SecretEditorViewModel(mockSession.Object, mockStrength.Object, text.Errors, null!, time, mockReport.Object, t, h)).ParamName);
        Assert.Equal("timeProvider", Assert.Throws<ArgumentNullException>(() => new SecretEditorViewModel(mockSession.Object, mockStrength.Object, text.Errors, mockCopy.Object, null!, mockReport.Object, t, h)).ParamName);
        Assert.Equal("reportService", Assert.Throws<ArgumentNullException>(() => new SecretEditorViewModel(mockSession.Object, mockStrength.Object, text.Errors, mockCopy.Object, time, null!, t, h)).ParamName);
        Assert.Equal("text", Assert.Throws<ArgumentNullException>(() => new SecretEditorViewModel(mockSession.Object, mockStrength.Object, text.Errors, mockCopy.Object, time, mockReport.Object, null!, h)).ParamName);
        Assert.Equal("history", Assert.Throws<ArgumentNullException>(() => new SecretEditorViewModel(mockSession.Object, mockStrength.Object, text.Errors, mockCopy.Object, time, mockReport.Object, t, null!)).ParamName);
    }

    [Fact]
    public async Task GivenNoSecret_WhenLoaded_ThenANewLoginWithItsFieldsInOrder()
    {
        // Arrange
        var sut = CreateSut();

        // Act
        await sut.LoadAsync(null);

        // Assert
        Assert.True(sut.IsNew);
        Assert.Equal(SecretType.Web, sut.SecretType);
        Assert.Null(sut.LastUpdatedAt);
        Assert.Equal(["Name", "Description", "UserName", "EmailAddress", "WebsiteUrl", "LoginUrl", "Password", "Tags", "Comments"], sut.Fields.Select(f => f.Name));
        Assert.True(sut.Fields.Single(f => f.Name == "Name").IsRequired);
        Assert.False(sut.Fields.Single(f => f.Name == "UserName").IsRequired);
        Assert.Equal(SecretFieldType.Password, sut.Fields.Single(f => f.Name == "Password").FieldType);
    }

    [Fact]
    public async Task GivenANewSecret_WhenItsKindChanges_ThenItsFieldsChange_KeepingSharedValues()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        await sut.SetValueAsync("Name", "Deploy");
        await sut.SetValueAsync("UserName", "bob");

        // Act
        sut.SelectType(SecretType.Aws);

        // Assert
        Assert.Equal(SecretType.Aws, sut.SecretType);
        Assert.Contains(sut.Fields, f => f.Name == "AccessKeyId");
        Assert.DoesNotContain(sut.Fields, f => f.Name == "UserName");
        Assert.Equal("Deploy", sut.GetValue("Name"));
    }

    [Fact]
    public async Task GivenASecret_WhenLoaded_ThenACopyOfItsValues()
    {
        // Arrange
        var secret = new WebSecret { Name = "Gmail", UserName = "bob", Password = "hunter2" };
        secrets.Add(secret);
        var sut = CreateSut();

        // Act
        await sut.LoadAsync(secret.Id);

        // Assert
        Assert.False(sut.IsNew);
        Assert.Equal(SecretType.Web, sut.SecretType);
        Assert.Equal("Gmail", sut.GetValue("Name"));
        Assert.Equal("hunter2", sut.GetValue("Password"));
        Assert.Equal(Strong, sut.GetStrength("Password"));
        Assert.Equal("Strong", sut.GetStrengthText("Password"));
        Assert.Equal(DateTimeKind.Utc, sut.LastUpdatedAt!.Value.Kind);
        await sut.SetValueAsync("Name", "Changed");
        Assert.Equal("Gmail", secret.Name);
    }

    [Fact]
    public async Task GivenASavedSecret_WhenItsKindChanges_ThenItHasUnsavedChanges_AndHiddenValuesAreKept()
    {
        // Arrange
        var secret = new WebSecret { Name = "Gmail", UserName = "bob", Password = "hunter2" };
        secrets.Add(secret);
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);

        // Act
        sut.SelectType(SecretType.Aws);

        // Assert
        Assert.Equal(SecretType.Aws, sut.SecretType);
        Assert.Contains(sut.Fields, f => f.Name == "AccessKeyId");
        Assert.DoesNotContain(sut.Fields, f => f.Name == "UserName");
        Assert.Equal("bob", sut.GetValue("UserName"));
        Assert.True(sut.HasUnsavedChanges);
    }

    [Fact]
    public async Task GivenASavedLogin_WhenItsKindChangesAndBack_ThenItsValuesAreAsTheyWere()
    {
        // Arrange
        var secret = new WebSecret { Name = "Gmail", UserName = "bob", Password = "hunter2" };
        secrets.Add(secret);
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);
        sut.SelectType(SecretType.None);

        // Act
        sut.SelectType(SecretType.Web);

        // Assert
        Assert.Equal(SecretType.Web, sut.SecretType);
        Assert.Equal("bob", sut.GetValue("UserName"));
        Assert.Equal("hunter2", sut.GetValue("Password"));
        Assert.Equal(Strong, sut.GetStrength("Password"));
        Assert.False(sut.HasUnsavedChanges);
    }

    [Fact]
    public async Task GivenALoginChangedToAws_WhenSaved_ThenAnAwsSecretIsSaved_KeepingTheLoginsValues()
    {
        // Arrange
        var secret = new WebSecret { Name = "Gmail", UserName = "bob", Password = "hunter2" };
        secrets.Add(secret);
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);
        sut.SelectType(SecretType.Aws);
        await sut.SetValueAsync("AccessKeyId", "AKIA");

        // Act
        await sut.SaveAsync();

        // Assert
        var aws = Assert.IsType<AwsCredentials>(saved);
        Assert.Equal(secret.Id, aws.Id);
        Assert.Equal(SecretType.Aws, aws.SecretType);
        Assert.Equal("AKIA", aws.AccessKeyId);
        Assert.Equal("bob", aws.GetData("UserName"));
        Assert.Equal("hunter2", aws.GetData("Password"));
    }

    [Fact]
    public async Task GivenAValueEnteredUnderAnotherKind_WhenSavedUnderThisOne_ThenTheValueIsSavedToo()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        await sut.SetValueAsync("Name", "Deploy");
        await sut.SetValueAsync("UserName", "  bob  ");
        sut.SelectType(SecretType.Aws);

        // Act
        await sut.SaveAsync();

        // Assert
        var aws = Assert.IsType<AwsCredentials>(saved);
        Assert.Equal("bob", aws.GetData("UserName"));
    }

    [Fact]
    public async Task GivenALogin_WhenOtherIsPicked_ThenEveryValueItHoldsIsShown_BeforeTagsAndComments()
    {
        // Arrange
        var secret = new WebSecret { Name = "Gmail", UserName = "bob", Password = "hunter2", Comments = "Work" };
        secrets.Add(secret);
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);

        // Act
        sut.SelectType(SecretType.None);

        // Assert
        Assert.Equal(["Name", "Description", "UserName", "Password", "Tags", "Comments"], sut.Fields.Select(f => f.Name));
        Assert.Equal(SecretFieldType.Password, sut.Fields.Single(f => f.Name == "Password").FieldType);
        Assert.DoesNotContain(sut.Fields, f => f.IsUnknown);
        Assert.Equal(Strong, sut.GetStrength("Password"));
    }

    [Fact]
    public async Task GivenASecretOfAKindSinceRemoved_WhenLoaded_ThenItIsOther_ShowingItsValuesAsSecrets()
    {
        // Arrange
        var secret = Removed("Fizzy", "Cherry");
        var sut = CreateSut();

        // Act
        await sut.LoadAsync(secret.Id);

        // Assert
        Assert.Equal(SecretType.None, sut.SecretType);
        Assert.Equal(["Name", "Description", "Flavour", "Tags", "Comments"], sut.Fields.Select(f => f.Name));
        var flavour = sut.Fields.Single(f => f.Name == "Flavour");
        Assert.True(flavour.IsUnknown);
        Assert.True(flavour.IsSecretValue);
        Assert.Equal("Cherry", sut.GetValue("Flavour"));
        Assert.False(sut.HasUnsavedChanges);
    }

    [Fact]
    public async Task GivenASecretOfAKindSinceRemoved_WhenItsValueIsChangedAndSaved_ThenItKeepsItsStoredKind()
    {
        // Arrange
        var secret = Removed("Fizzy", "Cherry");
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);
        await sut.SetValueAsync("Flavour", " Lime ");

        // Act
        var dirty = sut.HasUnsavedChanges;
        await sut.SaveAsync();

        // Assert
        Assert.True(dirty);
        Assert.Equal("Pop", saved!.GetData("SecretType"));
        Assert.Equal(" Lime ", saved.GetData("Flavour"));
    }

    [Fact]
    public async Task GivenASecretOfAKindSinceRemoved_WhenALoginIsPickedAndSaved_ThenItIsALogin_KeepingItsValues()
    {
        // Arrange
        var secret = Removed("Fizzy", "Cherry");
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);
        sut.SelectType(SecretType.Web);
        await sut.SetValueAsync("UserName", "bob");

        // Act
        await sut.SaveAsync();

        // Assert
        var web = Assert.IsType<WebSecret>(saved);
        Assert.Equal("Web", web.GetData("SecretType"));
        Assert.Equal("bob", web.UserName);
        Assert.Equal("Cherry", web.GetData("Flavour"));
    }

    [Fact]
    public async Task GivenWhatClypseKeepsAboutASecret_WhenSet_ThenItIsNotChanged()
    {
        // Arrange
        var secret = new WebSecret { Name = "Gmail" };
        secrets.Add(secret);
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);

        // Act
        await sut.SetValueAsync("SecretType", "Aws");
        await sut.SaveAsync();

        // Assert
        Assert.IsType<WebSecret>(saved);
        Assert.Equal("Web", saved.GetData("SecretType"));
        Assert.DoesNotContain(sut.Fields, f => f.Name == "SecretType");
    }

    [Fact]
    public async Task GivenTheListOfKinds_WhenToggled_ThenItOpensAndCloses_AndPickingOneClosesIt()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);

        // Act & Assert
        sut.ToggleTypeMenu();
        Assert.True(sut.IsTypeMenuOpen);
        sut.ToggleTypeMenu();
        Assert.False(sut.IsTypeMenuOpen);
        sut.ToggleTypeMenu();
        sut.SelectType(SecretType.Aws);
        Assert.False(sut.IsTypeMenuOpen);
        Assert.Equal(SecretType.Aws, sut.SecretType);
    }

    [Theory]
    [InlineData("Escape", false)]
    [InlineData("Enter", true)]
    public async Task GivenTheListOfKindsIsOpen_WhenAKeyIsPressed_ThenOnlyEscapeClosesIt(string key, bool open)
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        sut.ToggleTypeMenu();

        // Act
        var handled = sut.HandleTypeMenuKey(key);

        // Assert
        Assert.Equal(open, sut.IsTypeMenuOpen);
        Assert.Equal(!open, handled);
    }

    [Fact]
    public async Task GivenTheListOfKindsIsClosed_WhenEscapeIsPressed_ThenItIsNotHandled()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);

        // Act
        var handled = sut.HandleTypeMenuKey("Escape");

        // Assert
        Assert.False(handled);
        Assert.False(sut.IsTypeMenuOpen);
    }

    [Fact]
    public async Task GivenAChangedKind_WhenTheChangesAreDiscarded_ThenTheSavedKindIsShownAgain()
    {
        // Arrange
        var secret = new WebSecret { Name = "Gmail", UserName = "bob" };
        secrets.Add(secret);
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);
        sut.SelectType(SecretType.Aws);

        // Act
        sut.DiscardChanges();

        // Assert
        Assert.Equal(SecretType.Web, sut.SecretType);
        Assert.Contains(sut.Fields, f => f.Name == "UserName");
        Assert.False(sut.HasUnsavedChanges);
    }

    [Fact]
    public async Task GivenAnEditedSecret_WhenSaved_ThenTheSameSecretIsSavedWithItsNewValues()
    {
        // Arrange
        var secret = new WebSecret { Name = "Gmail", UserName = "bob", Password = " pass with spaces " };
        secret.UpdateTags(["old"]);
        secrets.Add(secret);
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);
        await sut.SetValueAsync("Name", "  Google mail  ");
        await sut.SetValueAsync("Tags", " email, , Personal,email ");
        await sut.SetValueAsync("UserName", string.Empty);

        // Act
        var result = await sut.SaveAsync();

        // Assert
        Assert.True(result);
        var web = Assert.IsType<WebSecret>(saved);
        Assert.Equal(secret.Id, web.Id);
        Assert.Equal(secret.CreatedAt, web.CreatedAt);
        Assert.Equal("Google mail", web.Name);
        Assert.Equal(" pass with spaces ", web.Password);
        Assert.Equal(["email", "Personal"], web.Tags);
        Assert.Null(web.UserName);
    }

    [Fact]
    public async Task GivenANewAwsSecret_WhenSaved_ThenAnAwsSecretIsSaved()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        sut.SelectType(SecretType.Aws);
        await sut.SetValueAsync("Name", "Deploy");
        await sut.SetValueAsync("AccessKeyId", "AKIA");

        // Act
        await sut.SaveAsync();

        // Assert
        var aws = Assert.IsType<AwsCredentials>(saved);
        Assert.Equal(SecretType.Aws, aws.SecretType);
        Assert.Equal("AKIA", aws.AccessKeyId);
    }

    [Fact]
    public async Task GivenSavingFails_WhenSaved_ThenTheErrorIsShown()
    {
        // Arrange
        mockSession.Setup(x => x.SaveAsync(It.IsAny<Secret>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ClypseException(ClypseErrorCodes.SecretInvalid, "Name"));
        var sut = CreateSut();
        await sut.LoadAsync(null);

        // Act
        var result = await sut.SaveAsync();

        // Assert
        Assert.False(result);
        Assert.Equal("The secret is missing: Name.", sut.Error);
        Assert.False(sut.IsWorking);
    }

    [Fact]
    public async Task GivenAPasswordField_WhenSet_ThenItsStrengthIsEstimated_ButNotForOtherFields()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        mockStrength.Invocations.Clear();

        // Act
        await sut.SetValueAsync("Password", "correct horse");
        await sut.SetValueAsync("Name", "Gmail");

        // Assert
        Assert.Equal(Strong, sut.GetStrength("Password"));
        Assert.Same(PasswordStrength.None, sut.GetStrength("Name"));
        mockStrength.Verify(x => x.EstimateAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GivenAPasswordField_WhenRevealedTwice_ThenItIsHiddenAgain()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);

        // Act & Assert
        Assert.False(sut.IsRevealed("Password"));
        sut.ToggleReveal("Password");
        Assert.True(sut.IsRevealed("Password"));
        sut.ToggleReveal("Password");
        Assert.False(sut.IsRevealed("Password"));
    }

    [Fact]
    public async Task GivenTheGenerator_WhenAPasswordIsChosen_ThenItIsPutInTheFieldAndShown()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        sut.OpenGenerator("Password");

        // Act
        await sut.CloseGeneratorAsync("generated!");

        // Assert
        Assert.Null(sut.GeneratingFor);
        Assert.Equal("generated!", sut.GetValue("Password"));
        Assert.True(sut.IsRevealed("Password"));
        Assert.Equal(Strong, sut.GetStrength("Password"));
    }

    [Fact]
    public async Task GivenTheGenerator_WhenClosedWithoutChoosing_ThenTheFieldIsUnchanged()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        await sut.SetValueAsync("Password", "mine");
        sut.OpenGenerator("Password");

        // Act
        await sut.CloseGeneratorAsync(null);

        // Assert
        Assert.Equal("mine", sut.GetValue("Password"));
        Assert.False(sut.IsRevealed("Password"));
    }

    [Fact]
    public async Task GivenASecret_WhenDeleteIsConfirmed_ThenItIsDeleted()
    {
        // Arrange
        var secret = new Secret { Name = "Gone" };
        secrets.Add(secret);
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);
        sut.ConfirmDelete(true);
        Assert.True(sut.IsConfirmingDelete);

        // Act
        var result = await sut.DeleteAsync();

        // Assert
        Assert.True(result);
        Assert.False(sut.IsConfirmingDelete);
        mockSession.Verify(x => x.DeleteAsync(secret.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GivenANewSecret_WhenDeleted_ThenNothingHappens()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);

        // Act
        sut.ConfirmDelete(true);
        var result = await sut.DeleteAsync();

        // Assert
        Assert.False(sut.IsConfirmingDelete);
        Assert.False(result);
        mockSession.Verify(x => x.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GivenDeletingFails_WhenDeleted_ThenTheErrorIsShown()
    {
        // Arrange
        var secret = new Secret { Name = "Gone" };
        secrets.Add(secret);
        mockSession.Setup(x => x.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ClypseException(ClypseErrorCodes.NoVaultOpen));
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);

        // Act
        var result = await sut.DeleteAsync();

        // Assert
        Assert.False(result);
        Assert.Equal("Open a vault first.", sut.Error);
    }

    [Fact]
    public async Task GivenAnEditor_WhenLoadedAgain_ThenItStartsAfresh()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        await sut.SetValueAsync("Name", "Draft");
        sut.ToggleReveal("Password");
        sut.OpenGenerator("Password");

        // Act
        await sut.LoadAsync(null);

        // Assert
        Assert.Equal(string.Empty, sut.GetValue("Name"));
        Assert.False(sut.IsRevealed("Password"));
        Assert.Null(sut.GeneratingFor);
    }

    [Fact]
    public async Task GivenFields_WhenCopied_ThenSecretValuesAreCopiedAsSecretsAndOthersAreNot()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        await sut.SetValueAsync("UserName", "bob");
        await sut.SetValueAsync("Password", "hunter2");

        // Act
        await sut.CopyAsync("UserName");
        await sut.CopyAsync("Password");

        // Assert
        mockCopy.Verify(x => x.CopyAsync("UserName", "bob", false), Times.Once);
        mockCopy.Verify(x => x.CopyAsync("Password", "hunter2", true), Times.Once);
    }

    [Fact]
    public async Task GivenAnAwsSecret_WhenLoaded_ThenItsSecretAccessKeyIsASecretValue()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);

        // Act
        sut.SelectType(SecretType.Aws);

        // Assert
        Assert.True(sut.Fields.Single(f => f.Name == "SecretAccessKey").IsSecretValue);
        Assert.False(sut.Fields.Single(f => f.Name == "AccessKeyId").IsSecretValue);
    }

    [Fact]
    public async Task GivenAKnownWeakPassword_WhenTypingPauses_ThenItIsShownAsKnownWeak()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        var changed = WaitForAllPropertiesChanged(sut);

        // Act
        await sut.SetValueAsync("Password", "password123");
        var before = sut.GetStrength("Password");
        time.Advance(SecretEditorViewModel.KnownPasswordCheckDelay);
        await changed;

        // Assert
        Assert.Equal(Strong, before);
        Assert.Equal(KnownWeak, sut.GetStrength("Password"));
    }

    [Fact]
    public async Task GivenAPasswordChangedBeforeTypingPauses_WhenThePauseComes_ThenOnlyTheLastValueIsChecked()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        mockStrength.Invocations.Clear();
        var changed = WaitForAllPropertiesChanged(sut);

        // Act
        await sut.SetValueAsync("Password", "password123");
        time.Advance(SecretEditorViewModel.KnownPasswordCheckDelay / 2);
        await sut.SetValueAsync("Password", "password1234");
        time.Advance(SecretEditorViewModel.KnownPasswordCheckDelay);
        await changed;

        // Assert
        Assert.Equal(Strong, sut.GetStrength("Password"));
        mockStrength.Verify(x => x.EstimateCheckingKnownPasswordsAsync("password1234", It.IsAny<CancellationToken>()), Times.Once);
        mockStrength.Verify(x => x.EstimateCheckingKnownPasswordsAsync("password123", It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GivenACheckWaiting_WhenAnotherSecretIsLoaded_ThenTheCheckIsCancelled()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        await sut.SetValueAsync("Password", "password123");
        mockStrength.Invocations.Clear();

        // Act
        await sut.LoadAsync(null);
        time.Advance(SecretEditorViewModel.KnownPasswordCheckDelay);
        await Task.Yield();

        // Assert
        mockStrength.Verify(x => x.EstimateCheckingKnownPasswordsAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Same(PasswordStrength.None, sut.GetStrength("Password"));
    }

    [Fact]
    public async Task GivenAField_WhenSetToNull_ThenItIsEmpty()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        await sut.SetValueAsync("Name", "Gmail");

        // Act
        await sut.SetValueAsync("Name", null);

        // Assert
        Assert.Equal(string.Empty, sut.GetValue("Name"));
    }

    [Fact]
    public async Task GivenANameThatIsNoField_WhenCopied_ThenItIsNotCopiedAsASecret()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);

        // Act
        await sut.CopyAsync("NotAField");

        // Assert
        mockCopy.Verify(x => x.CopyAsync("NotAField", It.IsAny<string>(), false), Times.Once);
    }

    [Fact]
    public async Task GivenTheGeneratorIsNotOpen_WhenClosedWithAPassword_ThenNoFieldChanges()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        await sut.SetValueAsync("Password", "mine");

        // Act
        await sut.CloseGeneratorAsync("generated");

        // Assert
        Assert.Equal("mine", sut.GetValue("Password"));
        Assert.Null(sut.GeneratingFor);
    }

    [Fact]
    public async Task GivenASaveRunning_WhenSavedOrDeletedAgain_ThenNeitherHappens()
    {
        // Arrange
        var secret = new Secret { Name = "Gmail" };
        secrets.Add(secret);
        var saving = new TaskCompletionSource<Secret>();
        mockSession.Setup(x => x.SaveAsync(It.IsAny<Secret>(), It.IsAny<CancellationToken>())).Returns(saving.Task);
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);
        var first = sut.SaveAsync();

        // Act
        var second = await sut.SaveAsync();
        var deleted = await sut.DeleteAsync();
        saving.SetResult(secret);

        // Assert
        Assert.False(second);
        Assert.False(deleted);
        Assert.True(await first);
        mockSession.Verify(x => x.SaveAsync(It.IsAny<Secret>(), It.IsAny<CancellationToken>()), Times.Once);
        mockSession.Verify(x => x.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Task WaitForAllPropertiesChanged(SecretEditorViewModel sut)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.PropertyChanged += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.PropertyName))
            {
                changed.TrySetResult();
            }
        };

        return changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task GivenASecretTheReportHasConcernsAbout_WhenLoaded_ThenItsPasswordAndUserNameSaySo()
    {
        // Arrange
        var secret = Login("Forum", "quietowl", "qwerty");
        var other = Login("Old Laptop", "quietowl", "qwerty");
        var changed = new DateTime(2024, 11, 26, 10, 0, 0, DateTimeKind.Utc);
        report = new VaultReport
        {
            VaultId = "v1",
            WeakPasswords = [new VaultReportWeakPassword { SecretId = secret.Id, Strength = KnownWeak }],
            ReusedPasswords = [new VaultReportReuse { SecretIds = [secret.Id, other.Id] }],
            ReusedUserNames = [new VaultReportReuse { SecretIds = [secret.Id, other.Id] }],
            OldPasswords = [new VaultReportOldPassword { SecretId = secret.Id, PasswordUpdatedAt = changed }],
        };
        var sut = CreateSut();

        // Act
        await sut.LoadAsync(secret.Id);

        // Assert
        Assert.Equal(
            [
                "This password is on the list of known weak passwords.",
                "This password is also used by Old Laptop.",
                "This password has not been changed since " + changed.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture) + ".",
            ],
            sut.GetConcerns(nameof(WebSecret.Password)));
        Assert.Equal(["This user name is also used by Old Laptop."], sut.GetConcerns(nameof(WebSecret.UserName)));
        Assert.Empty(sut.GetConcerns(nameof(Secret.Name)));
    }

    [Fact]
    public async Task GivenAWeakPassword_WhenItIsChangedInTheEditor_ThenItsConcernsNoLongerApply()
    {
        // Arrange
        var secret = Login("Recipes", "cookbook", "kitten7q");
        report = new VaultReport
        {
            VaultId = "v1",
            WeakPasswords = [new VaultReportWeakPassword { SecretId = secret.Id, Strength = new PasswordStrength { Estimation = PasswordComplexityEstimation.Weak } }],
        };
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);
        var before = sut.GetConcerns(nameof(WebSecret.Password));

        // Act
        await sut.SetValueAsync(nameof(WebSecret.Password), "Rc3$mWx8!fGt5@kNz1q");

        // Assert
        Assert.Equal(["This password is weak."], before);
        Assert.Empty(sut.GetConcerns(nameof(WebSecret.Password)));
    }

    [Fact]
    public async Task GivenANewSecret_OrAnotherVaultsReport_WhenLoaded_ThenThereAreNoConcerns()
    {
        // Arrange
        var secret = Login("Recipes", "cookbook", "kitten7q");
        report = new VaultReport
        {
            VaultId = "v2",
            WeakPasswords = [new VaultReportWeakPassword { SecretId = secret.Id, Strength = KnownWeak }],
        };
        var existing = CreateSut();
        var created = CreateSut();

        // Act
        await existing.LoadAsync(secret.Id);
        await created.LoadAsync(null);

        // Assert
        Assert.Empty(existing.GetConcerns(nameof(WebSecret.Password)));
        Assert.Empty(created.GetConcerns(nameof(WebSecret.Password)));
    }

    [Fact]
    public async Task GivenAnOpenEditor_WhenTheReportChanges_ThenItIsToldToDrawItsFieldsAgain()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        var changed = new List<string?>();
        sut.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // Act
        mockReport.Raise(x => x.Changed += null, EventArgs.Empty);

        // Assert
        Assert.Contains(nameof(SecretEditorViewModel.Fields), changed);
    }

    [Fact]
    public async Task GivenAReusedPasswordWhoseOtherSecretsHaveGone_WhenLoaded_ThenItIsNotAConcern()
    {
        // Arrange
        var secret = Login("Forum", "quietowl", "qwerty");
        report = new VaultReport { VaultId = "v1", ReusedPasswords = [new VaultReportReuse { SecretIds = [secret.Id, Guid.NewGuid().ToString()] }] };
        var sut = CreateSut();

        // Act
        await sut.LoadAsync(secret.Id);

        // Assert
        Assert.Empty(sut.GetConcerns(nameof(WebSecret.Password)));
    }

    [Fact]
    public async Task GivenAFieldWithNoValue_WhenItsConcernsAreRead_ThenThereAreNone()
    {
        // Arrange
        var secret = new WebSecret { Name = "No user name", Password = "qwerty" };
        secrets.Add(secret);
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);

        // Act
        var concerns = sut.GetConcerns(nameof(WebSecret.UserName));

        // Assert
        Assert.Empty(concerns);
    }

    [Fact]
    public async Task GivenNoOpenVault_WhenASecretsConcernsAreRead_ThenThereAreNone()
    {
        // Arrange
        var secret = Login("Forum", "quietowl", "qwerty");
        report = new VaultReport { VaultId = "v1", WeakPasswords = [new VaultReportWeakPassword { SecretId = secret.Id, Strength = KnownWeak }] };
        var sut = CreateSut();
        await sut.LoadAsync(secret.Id);
        mockSession.SetupGet(x => x.Vault).Returns((Vault?)null);

        // Act
        var concerns = sut.GetConcerns(nameof(WebSecret.Password));

        // Assert
        Assert.Empty(concerns);
    }

    [Fact]
    public async Task GivenADisposedEditor_WhenTheReportChanges_ThenItIsNotTold()
    {
        // Arrange
        var sut = CreateSut();
        await sut.LoadAsync(null);
        var changed = new List<string?>();
        sut.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // Act
        sut.Dispose();
        mockReport.Raise(x => x.Changed += null, EventArgs.Empty);

        // Assert
        Assert.DoesNotContain(nameof(SecretEditorViewModel.Fields), changed);
    }

    private WebSecret Login(string name, string userName, string password)
    {
        var secret = new WebSecret { Name = name, UserName = userName, Password = password };
        secrets.Add(secret);
        return secret;
    }

    // A secret of a kind, "Pop", that clypse no longer has: read as a plain secret, its kind stored as it was.
    private Secret Removed(string name, string flavour)
    {
        var secret = new Secret { Name = name };
        secret.SetData("SecretType", "Pop");
        secret.SetData("Flavour", flavour);
        secrets.Add(secret);
        return secret;
    }

    private FileHistoryViewModel CreateHistory()
    {
        var connectivity = new Mock<IConnectivityService>();
        connectivity.SetupGet(x => x.Status).Returns(new ConnectivityStatus { IsOnline = true });
        return new FileHistoryViewModel(mockHistory.Object, connectivity.Object, text.For<SyncUiText>(), text.Errors, new FakeTimeProvider());
    }

    private SecretEditorViewModel CreateSut() => new(mockSession.Object, mockStrength.Object, text.Errors, mockCopy.Object, time, mockReport.Object, text.For<ClypseText>(), CreateHistory());
}
