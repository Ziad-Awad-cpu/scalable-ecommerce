namespace Notifications.Worker.Services;

public enum CustomerEmailUnavailableReason
{
    CustomerNotFound,
    CustomerDisabled,
    EmailNotVerified,
    InvalidCustomerEmail
}

public sealed class CustomerEmailUnavailableException : Exception
{
    public CustomerEmailUnavailableReason Reason { get; }

    public CustomerEmailUnavailableException(
        CustomerEmailUnavailableReason reason,
        string message,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Reason = reason;
    }
}