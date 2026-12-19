namespace ChanPay.Cards;

public sealed class CardGenerationException : ArgumentException
{
    public CardGenerationException(string message)
        : base(message)
    {
    }

    public CardGenerationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
