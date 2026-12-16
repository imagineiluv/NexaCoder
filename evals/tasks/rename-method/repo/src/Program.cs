using Demo;

var calc = new Calculator();
Console.WriteLine(calc.Sum(2, 3));
Console.WriteLine(calc.Multiply(2, 3));
Console.WriteLine(new Report(calc).Build());
