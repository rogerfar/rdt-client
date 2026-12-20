using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using RdtClient.Data.Enums;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Helpers;

namespace RdtClient.Service.Test.Helpers;

public class DownloadPathSettingsValidatorTests
{
    [Theory]
    [InlineData(@"C:\Downloads")]
    [InlineData(@"M:\")]
    [InlineData("C:/RDT Downloads/tv-sonarr")]
    [InlineData(@"\\nas\share\Downloads")]
    [InlineData("//nas/share/Downloads")]
    [InlineData(@"\\nas\share")]
    [InlineData("/")]
    [InlineData("/data/downloads")]
    [InlineData("/data/backup:2026/downloads")]
    [InlineData(@"C:\Λήψεις\中文")]
    public void ValidateRoot_AcceptsPortableAbsolutePaths(String path)
    {
        DownloadPathSettingsValidator.ValidateRoot(path, "Mapped path");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidateRoot_OptionalBlankRootsInheritDownloadPath(String? path)
    {
        DownloadPathSettingsValidator.ValidateRoot(path, "Aria2c Download Path", allowEmpty: true);
        Assert.Throws<ValidationException>(() => DownloadPathSettingsValidator.ValidateRoot(path, "Download path"));
    }

    [Theory]
    [InlineData(@"C:\RdtClient-PathTest\test-downloadsC:\Downloads")]
    [InlineData(@"C:\Downloads\M:\D")]
    [InlineData(@"/data/downloadsC:\Downloads")]
    [InlineData("C:Downloads")]
    [InlineData(@"\Downloads")]
    [InlineData("Downloads")]
    [InlineData(@"\\server")]
    [InlineData(@"\\server\")]
    [InlineData(@"C:\Downloads\..\outside")]
    [InlineData("/data/../outside")]
    [InlineData("/data/./downloads")]
    [InlineData(@"C:\Downloads:stream")]
    [InlineData(@"C:\Down*loads")]
    [InlineData(@"C:\Down?loads")]
    [InlineData(@"C:\Down|loads")]
    [InlineData("C:\\Down\"loads")]
    [InlineData(@"C:\Down<loads")]
    [InlineData(@"C:\Downloads.")]
    [InlineData(@"C:\Downloads ")]
    [InlineData(@"C:\AUX\Downloads")]
    [InlineData(@"C:\LPT1.txt\Downloads")]
    [InlineData("C:\\Down\nloads")]
    [InlineData("/data/down\0loads")]
    [InlineData(@"\\?\C:\Downloads")]
    public void ValidateRoot_RejectsMalformedOrAmbiguousRootsWithFieldName(String path)
    {
        var exception = Assert.Throws<ValidationException>(() => DownloadPathSettingsValidator.ValidateRoot(path, "Mapped path"));
        Assert.StartsWith("Mapped path:", exception.Message);
    }

    [Fact]
    public void ValidateRoot_RejectsControlsEvenWhenOptionalRootIsOtherwiseBlank()
    {
        Assert.Throws<ValidationException>(() => DownloadPathSettingsValidator.ValidateRoot("\n", "Mapped path", allowEmpty: true));
    }

    [Fact]
    public void ValidateRoot_RejectsAnOverlongWindowsDirectoryComponent()
    {
        Assert.Throws<ValidationException>(() => DownloadPathSettingsValidator.ValidateRoot(@"C:\" + new String('x', 256), "Download path"));
    }

    [Theory]
    [InlineData(DownloadClient.Bezzad, true, false, false)]
    [InlineData(DownloadClient.Bezzad, false, false, true)]
    [InlineData(DownloadClient.Aria2c, true, true, true)]
    [InlineData(DownloadClient.Aria2c, false, true, true)]
    [InlineData(DownloadClient.Symlink, false, true, false)]
    [InlineData(DownloadClient.DownloadStation, false, true, false)]
    public void ValidateUpdates_RequiresAbsolutePathsOnlyForActiveManagedLayout(DownloadClient client,
                                                                                Boolean subfolder,
                                                                                Boolean strip,
                                                                                Boolean rejectsRelative)
    {
        var settings = new DbSettingsDownloadClient
        {
            Client = client,
            CreateSubfolderForSingleFile = subfolder,
            StripIndexerPrefix = strip
        };

        var updates = new List<SettingProperty>
        {
            new()
            {
                Key = "DownloadClient:DownloadPath",
                Value = "downloads/relative"
            }
        };

        var exception = Record.Exception(() => DownloadPathSettingsValidator.ValidateUpdates(updates, settings));

        if (rejectsRelative)
        {
            Assert.IsType<ValidationException>(exception);
        }
        else
        {
            Assert.Null(exception);
        }
    }

    [Fact]
    public void ValidateUpdates_ParsesJsonValuesAndValidatesEffectivePathsWhenEnablingManagedLayout()
    {
        var settings = new DbSettingsDownloadClient
        {
            DownloadPath = "legacy-relative",
            Client = DownloadClient.Symlink
        };

        var updates = new List<SettingProperty>
        {
            new()
            {
                Key = "DownloadClient:Client",
                Value = JsonSerializer.Deserialize<JsonElement>("1")
            },
            new()
            {
                Key = "DownloadClient:CreateSubfolderForSingleFile",
                Value = JsonSerializer.Deserialize<JsonElement>("false")
            }
        };

        var exception = Assert.Throws<ValidationException>(() => DownloadPathSettingsValidator.ValidateUpdates(updates, settings));
        Assert.StartsWith("Download path:", exception.Message);
    }

    [Fact]
    public void ValidateUpdates_UnchangedLegacyInvalidRootDoesNotBlockAnUnrelatedEdit()
    {
        var settings = new DbSettingsDownloadClient
        {
            MappedPath = @"C:\DownloadsC:\Downloads"
        };

        var updates = new List<SettingProperty>
        {
            new()
            {
                Key = "DownloadClient:MappedPath",
                Value = settings.MappedPath
            },
            new()
            {
                Key = "General:DownloadLimit",
                Value = 3
            }
        };

        DownloadPathSettingsValidator.ValidateUpdates(updates, settings);
    }

    [Fact]
    public void ValidateUpdates_MatchesFirstValueWinsSemanticsOfSettingData()
    {
        var settings = new DbSettingsDownloadClient();

        var updates = new List<SettingProperty>
        {
            new()
            {
                Key = "DownloadClient:MappedPath",
                Value = @"C:\DownloadsC:\Downloads"
            },
            new()
            {
                Key = "DownloadClient:MappedPath",
                Value = @"M:\D"
            }
        };

        Assert.Throws<ValidationException>(() => DownloadPathSettingsValidator.ValidateUpdates(updates, settings));
    }
}
