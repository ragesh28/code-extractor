namespace WorkbenchFixture;

internal static class Program
{
    public static int CalculateTotal(int quantity, int unitPrice) => checked(quantity * unitPrice);

    public static void Main() => Console.WriteLine(CalculateTotal(3, 12));
}
