namespace SiagroB1.Domain.Exceptions;

/// <summary>
/// A gravação foi enviada à Service Layer, mas não houve resposta conclusiva (timeout, conexão
/// caída, erro 5xx sem corpo do SAP). O documento pode ter sido criado ou não: quem chama deve
/// procurá-lo pela referência antes de repetir, senão duplica a nota.
/// </summary>
public class SapResultUnknownException(string message, Exception? innerException = null)
    : Exception(message, innerException);
