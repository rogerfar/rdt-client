namespace RdtClient.Service.Services.DebridClients;

/// <summary>The provider job is no longer usable, not just temporarily unreachable.</summary>
public class WebDownloadFailedException(String message, Exception? innerException = null) : InvalidOperationException(message, innerException);
