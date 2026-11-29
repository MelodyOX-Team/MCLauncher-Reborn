namespace MCLauncher.Core.Security;

public sealed class MachineKeyUnavailableException : Exception
{
    public MachineKeyUnavailableException(string message) : base(message)
    {
    }

    public MachineKeyUnavailableException(string message, Exception inner) : base(message, inner)
    {
    }
}
