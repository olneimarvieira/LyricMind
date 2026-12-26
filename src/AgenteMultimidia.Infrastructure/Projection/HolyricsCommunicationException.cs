using System.Net;

namespace AgenteMultimidia.Infrastructure.Projection;

/// <summary>
/// Falha de comunicação com o Holyrics que o <see cref="HttpClient"/> não relata como erro HTTP
/// (tempo esgotado ou resposta que não é JSON).
/// </summary>
public sealed class HolyricsCommunicationException(string message, Exception inner, HttpStatusCode? statusCode = null)
    : HttpRequestException(message, inner, statusCode);
