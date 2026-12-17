using StrictBff.AspNetCore;
using StrictBff.AspNetCore.Configuration;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddStrictBff(builder.Configuration.GetSection(BffOptions.SectionName));

var app = builder.Build();

app.UseStrictBff();
app.MapStrictBff();

app.Run();

public partial class Program;
