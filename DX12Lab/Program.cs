using System;
using System.IO;
using DX12Lab;

try
{
    var app = new DX12App();
    app.Run();
}
catch (Exception ex)
{
    string text = ex.ToString();
    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "crash.log"), text);
    Console.Error.WriteLine(text);
    throw;
}