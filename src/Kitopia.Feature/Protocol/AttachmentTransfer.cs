namespace Kitopia.Feature.DeviceCommunication.Protocol;

internal static class AttachmentTransfer
{
    // Sequence values on requests (otherwise the byte offset).
    public const long Query = -1;
    public const long BeginImage = -2;

    // Replies are a confirmed byte offset or one of these statuses.
    public const long Missing = -1;
    public const long Busy = -2;
    public const long Completed = -3;
    public const long Invalid = -4;

    public static readonly TimeSpan IdleLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ExchangeIdleTimeout = TimeSpan.FromSeconds(15);
}
