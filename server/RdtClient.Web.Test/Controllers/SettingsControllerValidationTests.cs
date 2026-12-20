using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Moq;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Services;
using RdtClient.Web.Controllers;

namespace RdtClient.Web.Test.Controllers;

public class SettingsControllerValidationTests
{
    [Fact]
    public async Task Update_PathValidationFailureReturnsBadRequestWithActionableFieldMessage()
    {
        var settings = new Mock<ISettings>();
        const String message = "Mapped path: more than one path appears to have been pasted into this field; remove the extra drive path.";
        settings.Setup(s => s.Update(It.IsAny<IList<SettingProperty>>())).ThrowsAsync(new ValidationException(message));
        var controller = new SettingsController(settings.Object, null!);

        var result = await controller.Update([
            new()
            {
                Key = "DownloadClient:MappedPath",
                Value = @"C:\DownloadsC:\Downloads"
            }
        ]);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(400, badRequest.StatusCode);
        Assert.Equal(message, badRequest.Value);
    }

    [Fact]
    public async Task Update_ValidSettingsReturnSuccess()
    {
        var settings = new Mock<ISettings>();
        settings.Setup(s => s.Update(It.IsAny<IList<SettingProperty>>())).Returns(Task.CompletedTask);
        var controller = new SettingsController(settings.Object, null!);

        var result = await controller.Update([
            new()
            {
                Key = "DownloadClient:MappedPath",
                Value = @"C:\Downloads"
            }
        ]);

        Assert.IsType<OkResult>(result);
    }
}
