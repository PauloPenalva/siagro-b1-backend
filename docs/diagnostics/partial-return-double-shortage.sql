-- Devolução parcial + conferência da entrega: linhas em que a quebra pode ter descontado o devolvido de novo.
-- SOMENTE LEITURA. Roda antes ou depois da migration AddSalesInvoiceItemReturnedQuantityAtDelivery.
--
-- Situacao:
--   DESCONTO EM DOBRO  a quebra apurada cobre todo o devolvido antes da conferência: o entregue foi digitado líquido.
--   CONFERIR           devolvido antes da conferência, mas a quebra é menor que ele (digitado cheio, ou misto).
--   SEM DATA           falta a data da devolução ou da conferência: não dá para saber a ordem.
-- Devolução posterior à conferência e devolução total não entram: nelas a conta antiga está certa.
-- Kg_a_devolver é o que o contrato de venda (e a liberação) consumiu a menos.
SET NOCOUNT ON;

WITH Devolvido AS (
    SELECT RI.SalesInvoiceItemOriginKey AS ItemKey,
           RI.Quantity,
           (SELECT MIN(COALESCE(A.ApprovedAt, A.CreatedAt))
              FROM SALES_CONTRACTS_ALLOCATIONS A WHERE A.SalesInvoiceItemKey = RI.[Key]) AS DevolvidoEm
    FROM SALES_INVOICES_ITEMS RI
    JOIN SALES_INVOICES R ON R.[Key] = RI.SalesInvoiceKey
    WHERE R.InvoiceType = 1          -- Return
      AND R.InvoiceStatus = 1        -- Confirmed
      AND RI.SalesInvoiceItemOriginKey IS NOT NULL
), Linha AS (
    SELECT I.[Key], I.SalesInvoiceKey, I.Quantity, I.DeliveredQuantity, I.QuantityLoss,
           I.Quantity - (I.DeliveredQuantity - I.QuantityLoss) AS Quebra,
           COALESCE((SELECT MAX(L.ChangedAt) FROM SALES_INVOICES_CHANGE_LOGS L
                      WHERE L.SalesInvoiceItemKey = I.[Key] AND L.Field = 'DeliveryStatus'), I.UpdatedAt) AS ConferidoEm,
           (SELECT SUM(D.Quantity) FROM Devolvido D WHERE D.ItemKey = I.[Key]) AS Devolvido
    FROM SALES_INVOICES_ITEMS I
    WHERE I.DeliveryStatus = 1       -- Closed
), Base AS (
    SELECT L.*,
           (SELECT COALESCE(SUM(D.Quantity), 0) FROM Devolvido D
             WHERE D.ItemKey = L.[Key] AND D.DevolvidoEm <= L.ConferidoEm) AS DevolvidoAntes,
           (SELECT COUNT(*) FROM Devolvido D WHERE D.ItemKey = L.[Key] AND D.DevolvidoEm IS NULL) AS SemData
    FROM Linha L
    WHERE L.Devolvido > 0 AND L.Devolvido < L.Quantity
)
SELECT CASE WHEN B.ConferidoEm IS NULL OR B.SemData > 0 THEN 'SEM DATA'
            WHEN B.Quebra >= B.DevolvidoAntes THEN 'DESCONTO EM DOBRO'
            ELSE 'CONFERIR' END AS Situacao,
       C.Code AS Contrato,
       C.Status AS StatusContrato,
       INV.InvoiceNumber AS Documento, INV.TaxDocumentNumber AS NF, INV.CardName AS Cliente,
       B.Quantity AS Faturado, B.Devolvido, B.DevolvidoAntes, B.DeliveredQuantity AS Entregue, B.QuantityLoss AS Desconto,
       B.Quebra AS QuebraApurada,
       CASE WHEN B.Quebra >= B.DevolvidoAntes THEN B.DevolvidoAntes END AS Kg_a_devolver,
       (SELECT COALESCE(SUM(T.NetWeight), 0) FROM STORAGE_TRANSACTIONS T
         WHERE T.DischargeSalesInvoiceItemKey = B.[Key] AND T.TransactionType = 16
           AND T.TransactionStatus <> 2) AS QuebraLancadaNaCompra,
       B.ConferidoEm
FROM Base B
JOIN SALES_INVOICES INV ON INV.[Key] = B.SalesInvoiceKey
LEFT JOIN SALES_CONTRACTS_ALLOCATIONS A ON A.SalesInvoiceItemKey = B.[Key] AND A.OwnsDeliveryDifference = 1
LEFT JOIN SALES_CONTRACTS C ON C.[Key] = A.SalesContractKey
WHERE B.DevolvidoAntes > 0 OR B.SemData > 0 OR B.ConferidoEm IS NULL
ORDER BY Situacao, Contrato, Documento;
