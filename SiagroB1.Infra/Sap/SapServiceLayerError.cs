using System.Text.Json;
using SiagroB1.Domain.Exceptions;

namespace SiagroB1.Infra.Sap;

/// <summary>Leitura do corpo de erro da Service Layer e tradução de falha HTTP em exceção do SiagroB1.</summary>
public static class SapServiceLayerError
{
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
    /// conexão). Mensagem do SAP presente = recusa definitiva. Numa gravação, sem resposta ou 5xx sem
    /// mensagem do SAP o resultado é desconhecido: o documento pode existir.
    /// </summary>
    public static Exception Translate(int? statusCode, string? sapMessage, bool isWrite, Exception? inner = null)
    {
        if (!string.IsNullOrWhiteSpace(sapMessage))
        {
            return new DefaultException("O SAP recusou: " + sapMessage);
        }

        var noAnswer = statusCode is null || statusCode >= 500;
        if (noAnswer && isWrite)
        {
            return new SapResultUnknownException(
                statusCode is null
                    ? "O SAP não respondeu a tempo; não se sabe se a gravação foi feita."
                    : $"O SAP respondeu com erro HTTP {statusCode} sem explicação; não se sabe se a gravação foi feita.",
                inner);
        }

        return new DefaultException(statusCode is null
            ? "Não foi possível falar com o SAP pela Service Layer (sem resposta)."
            : $"O SAP recusou a requisição (HTTP {statusCode}).");
    }
}
