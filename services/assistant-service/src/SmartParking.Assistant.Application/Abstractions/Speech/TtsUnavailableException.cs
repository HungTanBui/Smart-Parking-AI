using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text;
using Microsoft.Extensions.Options;

namespace SmartParking.Assistant.Application.Abstractions.Speech;

public sealed class TtsUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
