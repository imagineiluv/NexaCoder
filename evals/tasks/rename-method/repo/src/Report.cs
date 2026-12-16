namespace Demo;

public class Report(Calculator calc)
{
    private readonly Calculator _calc = calc;

    // "Sum" in a string or comment is not a call and may stay.
    public string Build() => $"Sum: {_calc.Sum(1, 1)}";
}
