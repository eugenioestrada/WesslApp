using System.Text.Json.Serialization;

namespace Wessl.Infrastructure;

[JsonSerializable(typeof(string[]), TypeInfoPropertyName = "CommandArguments")]
internal sealed partial class WslcJsonContext : JsonSerializerContext
{
}
