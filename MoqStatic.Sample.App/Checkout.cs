namespace Demo;

public sealed class Checkout(PriceSource prices)
{
    public int Total(int id, int quantity) => prices.Read(id) * quantity;
}
