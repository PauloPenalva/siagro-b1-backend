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

        return new DefaultException(statusCode switch
        {
            null => NoResponseMessage,
            >= 400 and < 500 => $"O SAP recusou a requisição (HTTP {statusCode}).",
            _ => $"{ServiceFailedPrefix} (HTTP {statusCode})."
        });
    }
}
