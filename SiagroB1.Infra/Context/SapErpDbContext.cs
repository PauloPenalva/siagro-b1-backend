using Microsoft.EntityFrameworkCore;
using SiagroB1.Domain.Entities.SAP;

namespace SiagroB1.Infra.Context
{
    public class SapErpDbContext(DbContextOptions<SapErpDbContext> options) : DbContext(options)
    {
        public DbSet<BusinessPartner> BusinessPartners { get; set; }
        public DbSet<Item> Items { get; set; }
        public DbSet<UnitOfMeasure> UnitsOfMeasure { get; set; }
        public DbSet<Agent> Agents { get; set; }

        /// <summary>Centros de custo do SAP (OPRC), somente leitura.</summary>
        public DbSet<CostCenter> CostCenters { get; set; }

        /// <summary>Plano de contas do SAP (OACT), somente leitura.</summary>
        public DbSet<LedgerAccount> LedgerAccounts { get; set; }

        public DbSet<Usage> Usages { get; set; }
        
        public DbSet<Address> Addresses { get; set; }

        /// <summary>Extensão fiscal do endereço (CRD7): CNPJ, CPF e IE.</summary>
        public DbSet<AddressTaxExtension> AddressTaxExtensions { get; set; }

        /// <summary>Municípios (OCNT), referenciados por CRD1.County.</summary>
        public DbSet<County> Counties { get; set; }

        /// <summary>Pessoas de contato do parceiro (OCPR).</summary>
        public DbSet<ContactPerson> ContactPersons { get; set; }

        /// <summary>Cadastro de usuários do SAP (OUSR), espelhado em USERS quando Erp = SAPB1.</summary>
        public DbSet<SapUser> SapUsers { get; set; }

        /// <summary>A/R Invoice do SAP (OINV), somente leitura.</summary>
        public DbSet<SapInvoice> SapInvoices { get; set; }

        /// <summary>Linhas da A/R Invoice (INV1), somente leitura.</summary>
        public DbSet<SapInvoiceLine> SapInvoiceLines { get; set; }

        /// <summary>Transporte da A/R Invoice (INV12), somente leitura.</summary>
        public DbSet<SapInvoiceTransport> SapInvoiceTransports { get; set; }

        /// <summary>A/R Credit Memo do SAP (ORIN): NF de devolução de venda. Somente leitura.</summary>
        public DbSet<SapCreditMemo> SapCreditMemos { get; set; }

        /// <summary>Linhas do A/R Credit Memo (RIN1), somente leitura.</summary>
        public DbSet<SapCreditMemoLine> SapCreditMemoLines { get; set; }

        /// <summary>A/P Invoice do SAP (OPCH): nota de entrada de terceiro (GAC-1226 fatia 3). Somente leitura.</summary>
        public DbSet<SapPurchaseInvoice> SapPurchaseInvoices { get; set; }

        /// <summary>Linhas da A/P Invoice (PCH1), somente leitura.</summary>
        public DbSet<SapPurchaseInvoiceLine> SapPurchaseInvoiceLines { get; set; }

        /// <summary>Imposto por linha da A/P Invoice (PCH4), somente leitura.</summary>
        public DbSet<SapPurchaseInvoiceLineTax> SapPurchaseInvoiceLineTaxes { get; set; }

        /// <summary>Documentos referenciados pela A/P Invoice (PCH21), somente leitura.</summary>
        public DbSet<SapPurchaseInvoiceReference> SapPurchaseInvoiceReferences { get; set; }

        /// <summary>Grupos de parceiros (OCRG), somente leitura.</summary>
        public DbSet<SapPartnerGroup> SapPartnerGroups { get; set; }

        /// <summary>Códigos de retenção de imposto (OWHT), somente leitura.</summary>
        public DbSet<SapWithholdingTaxCode> SapWithholdingTaxCodes { get; set; }

        /// <summary>Retenções da A/P Invoice (PCH5), somente leitura.</summary>
        public DbSet<SapPurchaseInvoiceWithholding> SapPurchaseInvoiceWithholdings { get; set; }

        /// <summary>A/P Credit Memo do SAP (ORPC): nota da devolução de compra (GAC-1226 fatia 5). Somente leitura.</summary>
        public DbSet<SapPurchaseCreditNote> SapPurchaseCreditNotes { get; set; }

        /// <summary>Linhas da A/P Credit Memo (RPC1), somente leitura.</summary>
        public DbSet<SapPurchaseCreditNoteLine> SapPurchaseCreditNoteLines { get; set; }

        /// <summary>Imposto por linha da A/P Credit Memo (RPC4), somente leitura.</summary>
        public DbSet<SapPurchaseCreditNoteLineTax> SapPurchaseCreditNoteLineTaxes { get; set; }

        /// <summary>Retenções da A/P Credit Memo (RPC5), somente leitura.</summary>
        public DbSet<SapPurchaseCreditNoteWithholding> SapPurchaseCreditNoteWithholdings { get; set; }

        /// <summary>Tipos de imposto (OSTT), somente leitura.</summary>
        public DbSet<SapSalesTaxType> SapSalesTaxTypes { get; set; }

        /// <summary>Sequências de numeração de NF (NFN1), somente leitura, sem chave.</summary>
        public DbSet<SapNfSequence> NfSequences { get; set; }

        /// <summary>Depósitos de estoque do SAP (OWHS), somente leitura.</summary>
        public DbSet<SapStockWarehouse> StockWarehouses { get; set; }

        /// <summary>Condições de pagamento do SAP (OCTG), somente leitura.</summary>
        public DbSet<SapPaymentTerm> PaymentTerms { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Address>()
                .HasKey(a => new { a.CardCode, a.AddressName, a.AdresType });

            modelBuilder.Entity<AddressTaxExtension>()
                .HasKey(a => new { a.CardCode, a.AddressName, a.AddressType });

            modelBuilder.Entity<Address>()
                .HasOne(a => a.BusinessPartner)
                .WithMany(bp => bp.Addresses)
                .HasForeignKey(a => a.CardCode);

            modelBuilder.Entity<SapInvoiceLine>()
                .HasKey(l => new { l.DocEntry, l.LineNum });

            modelBuilder.Entity<SapInvoiceLine>()
                .HasOne(l => l.Invoice)
                .WithMany(i => i.Lines)
                .HasForeignKey(l => l.DocEntry);

            modelBuilder.Entity<SapCreditMemoLine>()
                .HasKey(l => new { l.DocEntry, l.LineNum });

            modelBuilder.Entity<SapCreditMemoLine>()
                .HasOne(l => l.CreditMemo)
                .WithMany(c => c.Lines)
                .HasForeignKey(l => l.DocEntry);

            modelBuilder.Entity<SapPurchaseInvoiceLine>()
                .HasKey(l => new { l.DocEntry, l.LineNum });

            modelBuilder.Entity<SapPurchaseInvoiceLineTax>()
                .HasKey(t => new { t.DocEntry, t.LineNum, t.StaType });

            modelBuilder.Entity<SapPurchaseInvoiceReference>()
                .HasKey(r => new { r.DocEntry, r.LineNum, r.RefType });

            modelBuilder.Entity<SapPurchaseInvoiceWithholding>()
                .HasKey(w => new { w.AbsEntry, w.LineNum });

            modelBuilder.Entity<SapPurchaseCreditNoteLine>()
                .HasKey(l => new { l.DocEntry, l.LineNum });

            modelBuilder.Entity<SapPurchaseCreditNoteLineTax>()
                .HasKey(t => new { t.DocEntry, t.LineNum, t.StaType });

            modelBuilder.Entity<SapPurchaseCreditNoteWithholding>()
                .HasKey(w => new { w.AbsEntry, w.LineNum });

            modelBuilder.Entity<SapInvoiceTransport>()
                .HasOne(t => t.Invoice)
                .WithOne(i => i.Transport)
                .HasForeignKey<SapInvoiceTransport>(t => t.DocEntry);
        }

    }
}