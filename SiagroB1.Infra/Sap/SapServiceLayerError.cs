using System.Text.Json;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Infra.Sap;

/// <summary>Leitura do corpo de erro da Service Layer e tradução de falha HTTP em exceção do SiagroB1.</summary>
public static class SapServiceLayerError
{
    /// <summary>Leitura sem resposta da Service Layer (timeout ou conexão): falha de conectividade, não recusa.</summary>
    public const string NoResponseMessage = "Não foi possível falar com o SAP pela Service Layer (sem resposta).";

    /// <summary>Começo da mensagem de 5xx sem texto do SAP: a Service Layer falhou, não avaliou o pedido.</summary>
    public const string ServiceFailedPrefix = "A Service Layer do SAP falhou";

    /// <summary>Login recusado pela Service Layer (usuário, senha ou banco): nada foi enviado ao SAP.</summary>
    public const string LoginRefusedMessage = "A Service Layer do SAP recusou o login (usuário, senha ou banco).";

    /// <summary>Chave em <see cref="Exception.Data"/> da marca "a Service Layer não está disponível".</summary>
    private const string UnavailableKey = "SiagroB1.SapServiceLayerUnavailable";

    /// <summary>
    /// Marca a falha que vale para a rodada inteira (sem resposta, Service Layer falhou, não configurada, login
    /// recusado), em oposição a um erro ligado a um documento. A exceção continua <see cref="DefaultException"/> (as
    /// telas mostram a mensagem); a marca vai em <see cref="Exception.Data"/>, sem depender do texto.
    /// </summary>
    public static TException MarkUnavailable<TException>(TException exception, SapServiceLayerUnavailability reason)
        where TException : Exception
    {
        exception.Data[UnavailableKey] = reason;
        return exception;
    }

    /// <summary>Motivo da marca de <see cref="MarkUnavailable{TException}"/>; nulo = não marcada.</summary>
    public static SapServiceLayerUnavailability? UnavailabilityOf(Exception exception) =>
        exception.Data[UnavailableKey] as SapServiceLayerUnavailability?;

    /// <summary>
    /// Falha da Service Layer que para a rodada (esboços e limpeza de órfãos): conectividade, resultado desconhecido,
    /// a marca de <see cref="MarkUnavailable{TException}"/> — inclusive o login recusado, que repetido por documento
    /// pode bloquear o usuário do SAP. Os prefixos de mensagem ficam só como reserva para exceção criada sem a marca.
    /// </summary>
    public static bool StopsTheRound(Exception exception) => exception switch
    {
        SapResultUnknownException or HttpRequestException or TimeoutException or OperationCanceledException
            or IOException => true,
        _ when UnavailabilityOf(exception) is not null => true,
        DefaultException d => d.Message.StartsWith(NoResponseMessage, StringComparison.Ordinal)
                              || d.Message.StartsWith(ServiceFailedPrefix, StringComparison.Ordinal)
                              || d.Message.StartsWith(LoginRefusedMessage, StringComparison.Ordinal)
                              || d.Message.StartsWith(SapServiceLayerOptions.NotConfiguredPrefix, StringComparison.Ordinal),
        _ => false,
    };

    /// <summary>
    /// O SAP recusou o login? 401 em qualquer chamada (o B1SLayer já refez o login uma vez sozinho) ou 4xx no próprio
    /// <c>POST /Login</c>.
    /// </summary>
    public static bool IsLoginRefusal(int? statusCode, string? requestPath) =>
        statusCode == 401
        || (statusCode is >= 400 and < 500
            && requestPath is not null
            && requestPath.TrimEnd('/').EndsWith("/Login", StringComparison.OrdinalIgnoreCase));

    /// <summary>Recusa definitiva (nada foi gravado) com a marca de login recusado.</summary>
    public static DefaultException LoginRefused(string? sapMessage) =>
        MarkUnavailable(new DefaultException(string.IsNullOrWhiteSpace(sapMessage)
            ? LoginRefusedMessage
            : $"{LoginRefusedMessage} {sapMessage}"), SapServiceLayerUnavailability.LoginRefused);

    /// <summary>
    /// Texto de <c>error.message</c>. Conforme a versão da Service Layer, <c>message</c> vem como texto
    /// ou como objeto <c>{"lang":"en-us","value":"..."}</c>; aceita os dois. Corpo que não é JSON do
    /// SAP → <c>null</c>.
    /// </summary>
    public static string? Parse(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object
                || !error.TryGetProperty("message", out var message))
            {
                return null;
            }

            var text = message.ValueKind switch
            {
                JsonValueKind.String => message.GetString(),
                JsonValueKind.Object when message.TryGetProperty("value", out var value)
                                          && value.ValueKind == JsonValueKind.String => value.GetString(),
                _ => null
            };
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Regra única de tradução. <paramref name="statusCode"/> nulo = nenhuma resposta (timeout ou
    /// conexão).
    /// - Mensagem do SAP presente = recusa definitiva, INCLUSIVE em 5xx (decisão registrada): o corpo de
    ///   erro do SAP diz que ele avaliou e rejeitou o pedido.
    /// - Numa gravação sem mensagem do SAP, só 4xx é recusa. Sem resposta, 5xx ou até status de sucesso
    ///   (corpo do 201 truncado ou ilegível) deixam o resultado desconhecido: o documento pode existir.
    /// </summary>
    public static Exception Translate(int? statusCode, string? sapMessage, bool isWrite, Exception? inner = null)
    {
        if (!string.IsNullOrWhiteSpace(sapMessage))
        {
            return new DefaultException("O SAP recusou: " + sapMessage);
        }

        var definiteRefusal = statusCode is >= 400 and < 500;
        if (!definiteRefusal && isWrite)
        {
            return new SapResultUnknownException(
                statusCode is null
                    ? "O SAP não respondeu a tempo; não se sabe se a gravação foi feita."
                    : $"O SAP respondeu HTTP {statusCode} sem uma resposta legível; não se sabe se a gravação foi feita.",
                inner);
        }

        var error = new DefaultException(statusCode switch
        {
            null => NoResponseMessage,
            >= 400 and < 500 => $"O SAP recusou a requisição (HTTP {statusCode}).",
            _ => $"{ServiceFailedPrefix} (HTTP {statusCode})."
        });

        return statusCode switch
        {
            null => MarkUnavailable(error, SapServiceLayerUnavailability.NoResponse),
            >= 400 and < 500 => error,
            _ => MarkUnavailable(error, SapServiceLayerUnavailability.ServiceFailed),
        };
    }
}

/// <summary>Por que a Service Layer não pode ser usada nesta rodada (marca de <see cref="SapServiceLayerError"/>).</summary>
public enum SapServiceLayerUnavailability
{
    NoResponse,
    ServiceFailed,
    NotConfigured,
    LoginRefused,
}
