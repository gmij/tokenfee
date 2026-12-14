using TokenFee.Api;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddTokenFee(builder.Configuration, builder.Environment);

var app = builder.Build();
app.MapTokenFeeEndpoints();
app.Run();

public partial class Program { }
