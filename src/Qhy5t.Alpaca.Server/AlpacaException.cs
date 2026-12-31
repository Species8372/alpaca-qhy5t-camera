namespace Qhy5t.Alpaca.Server;

internal sealed class AlpacaException : Exception
{
    public AlpacaException(int number, string message) : base(message) => Number = number;

    public int Number { get; }

    public static AlpacaException NotImplemented(string member) =>
        new(0x400, $"{member} is not implemented.");

    public static AlpacaException InvalidValue(string message) =>
        new(0x401, message);

    public static AlpacaException InvalidOperation(string message) =>
        new(0x40B, message);

    public static AlpacaException NotConnected() =>
        new(0x407, "The camera is not connected.");

    public static AlpacaException Driver(string message) =>
        new(0x500, message);
}
