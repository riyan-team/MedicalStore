using MedicalStore.Common.Constants;
using MedicalStore.Common.Helpers;
using MedicalStore.DAL;
using MedicalStore.DAL.Entities;
using Microsoft.EntityFrameworkCore;

namespace MedicalStore.BLL.Services
{
    public class ReturnService
    {
        // ---- Tax on returns -------------------------------------------------------------
        // A return against a bill gives back the tax that bill charged (and charges the same
        // rate on goods swapped onto it). A return with no bill, and a replacement that becomes
        // a new sale, use the tax rate set in Settings today. The screens call these same
        // helpers, so what they show is exactly what gets saved.

        /// <summary>Tax rate (%) a bill was charged. With no bill: the rate in Settings.</summary>
        public static decimal TaxRateOf(Sale? sale)
        {
            decimal setting = Math.Max(0m, AppConstants.TaxRate);
            if (sale == null) return setting;

            decimal taxable = sale.SubTotal - sale.Discount;
            if (sale.Tax <= 0 || taxable <= 0) return 0m;

            // The bill's tax was taxable x rate, rounded. If today's setting gives the same
            // figure, that was the rate; otherwise work it out from what the bill stored.
            decimal step = AppConstants.EnableTwoDecimalPlaces ? 0.01m : 1m;
            if (setting > 0 && Math.Abs((taxable * setting / 100m).RoundCurrency() - sale.Tax) <= step)
                return setting;
            return Math.Round(sale.Tax / taxable * 100m, 2);
        }

        /// <summary>Tax on an amount at a rate (%), rounded the way sales round it.</summary>
        public static decimal TaxOn(decimal amount, decimal ratePercent) =>
            ratePercent > 0 && amount != 0 ? (amount * ratePercent / 100m).RoundCurrency() : 0m;

        /// <summary>Return against a bill: tax given back on the returned goods and charged on the
        /// replacement goods, both at the bill's own rate.</summary>
        public static (decimal Rate, decimal ReturnedTax, decimal ReplacementTax) InvoiceReturnTax(
            Sale sale, decimal returnedValue, decimal replacementValue)
        {
            decimal rate = TaxRateOf(sale);
            decimal replacementTax = TaxOn(replacementValue, rate);
            // Never give back more tax than the bill still holds (paisa rounding on the last item).
            decimal returnedTax = Math.Min(TaxOn(returnedValue, rate), Math.Max(0m, sale.Tax + replacementTax));
            return (rate, returnedTax, replacementTax);
        }

        /// <summary>Return from the Manual Refund page: the returned goods use the bill's rate when
        /// an invoice is given, else today's setting; replacements are a new sale at today's setting.</summary>
        public static (decimal ReturnRate, decimal ReturnedTax, decimal ReplaceRate, decimal ReplacementTax) DirectReturnTax(
            Sale? invoice, decimal returnedValue, decimal replacementValue)
        {
            decimal returnRate  = TaxRateOf(invoice);
            decimal replaceRate = Math.Max(0m, AppConstants.TaxRate);
            decimal returnedTax = TaxOn(returnedValue, returnRate);
            if (invoice != null) returnedTax = Math.Min(returnedTax, Math.Max(0m, invoice.Tax));
            return (returnRate, returnedTax, replaceRate, TaxOn(replacementValue, replaceRate));
        }

        public (bool Success, string Message, Return? Return) ProcessReturn(
            int saleId, 
            int customerId, 
            List<(int ProductId, int Qty, decimal UnitPrice)> returnedItems, 
            List<(int ProductId, int Qty, decimal UnitPrice)> replacedItems,
            decimal refundPaid, 
            decimal extraReceived,
            decimal salesAdjustment,
            string returnType,
            string? notes,
            bool restockItems = true)
        {
            using var db = new AppDbContext();
            using var transaction = db.Database.BeginTransaction();

            try
            {
                var sale = db.Sales
                    .Include(s => s.Items)
                    .FirstOrDefault(s => s.Id == saleId);

                if (sale == null)
                    return (false, "Sale not found.", null);

                var existingReturns = db.Returns.Include(r => r.Items).Where(r => r.SaleId == saleId).ToList();
                var customer = db.Customers.Find(customerId);

                var ret = new Return
                {
                    SaleId = saleId,
                    CustomerId = customerId,
                    Date = DateTime.Now,
                    Notes = notes,
                    ReturnType = returnType,
                    Items = new List<ReturnItem>(),
                    ReplacementItems = new List<ReplacementItem>()
                };

                decimal returnedTotal = 0;
                foreach (var item in returnedItems)
                {
                    var saleItem = sale.Items.FirstOrDefault(i => i.ProductId == item.ProductId);
                    if (saleItem == null) return (false, $"Product ID {item.ProductId} was not part of this sale.", null);

                    int previouslyReturned = existingReturns.SelectMany(r => r.Items).Where(i => i.ProductId == item.ProductId).Sum(i => i.Quantity);
                    if (item.Qty + previouslyReturned > saleItem.Quantity)
                        return (false, $"Return quantity for {item.ProductId} exceeds sold quantity.", null);

                    decimal lineTotal = item.Qty * item.UnitPrice;
                    returnedTotal += lineTotal;

                    ret.Items.Add(new ReturnItem { ProductId = item.ProductId, Quantity = item.Qty, UnitPrice = item.UnitPrice, Total = lineTotal });

                    // Restock only when items are resalable. Defective/scrapped items
                    // (restockItems = false) are removed from sale but NOT added back to stock.
                    if (restockItems)
                    {
                        var product = db.Products.Find(item.ProductId);
                        if (product != null)
                        {
                            int cur = product.StockUnits > 0 ? product.StockUnits : product.Quantity;
                            product.StockUnits = cur + item.Qty;
                            product.Quantity   = product.StockUnits; // keep in sync
                        }
                    }
                }

                decimal replacementTotal = 0;
                decimal replacementProfit = 0;
                foreach (var item in replacedItems)
                {
                    var product = db.Products.Find(item.ProductId);
                    if (product == null) return (false, $"Replacement product ID {item.ProductId} not found.", null);
                    int availStock = product.StockUnits > 0 ? product.StockUnits : product.Quantity;
                    if (availStock < item.Qty) return (false, $"Insufficient stock for replacement product {product.Name}.", null);

                    decimal lineTotal = item.Qty * item.UnitPrice;
                    replacementTotal += lineTotal;

                    // Cost basis is the purchase cost, not product.UnitPrice (which is a selling price).
                    decimal itemPurchasePrice = product.PurchasePrice > 0 ? product.PurchasePrice : product.UnitPrice;
                    replacementProfit += (item.UnitPrice - itemPurchasePrice) * item.Qty;

                    ret.ReplacementItems.Add(new ReplacementItem { ProductId = item.ProductId, Quantity = item.Qty, UnitPrice = item.UnitPrice, Total = lineTotal });
                    product.Quantity  -= item.Qty;
                    product.StockUnits = product.Quantity; // keep in sync
                }

                // Tax: the bill's tax comes back with the goods, and goods swapped onto the
                // bill carry the same rate. Totals below are what the customer actually paid.
                var (_, returnedTax, replacementTax) = InvoiceReturnTax(sale, returnedTotal, replacementTotal);
                decimal returnedNet    = returnedTotal;
                decimal replacementNet = replacementTotal;
                returnedTotal    += returnedTax;
                replacementTotal += replacementTax;

                ret.TotalAmount = returnedTotal;
                ret.ReplaceAmount = replacementTotal;
                ret.Tax = returnedTax;
                ret.ReplaceTax = replacementTax;
                ret.RefundAmount = refundPaid; // Amount actually given to customer

                // Net difference logic
                // If replacementTotal > returnedTotal, customer should pay (extraReceived)
                // If replacementTotal < returnedTotal, store should refund (refundPaid)
                
                // Update customer balance if it's not a walk-in or even if it is, 
                // but usually balance is for credit customers.
                if (customer != null && !customer.IsWalkIn)
                {
                    // The net financial impact on the customer's balance.
                    // Positive value means customer owes more, negative means customer owes less (or store owes customer).
                    // (replacementTotal - returnedTotal) is the net value of items exchanged.
                    // If positive, customer owes this amount. If negative, store owes this amount.
                    // extraReceived is cash paid by customer, reduces what they owe.
                    // refundPaid is cash given to customer, increases what store owes (or reduces what customer owes).
                    decimal netItemValueDifference = replacementTotal - returnedTotal;
                    decimal netCashTransaction = extraReceived - refundPaid; // Positive if customer paid, negative if customer received.
                    
                    // The customer's balance should reflect the net item value difference minus any cash transaction.
                    // If netItemValueDifference is positive (customer owes), and customer paid extraReceived, their balance decreases by extraReceived.
                    // If netItemValueDifference is negative (store owes), and store paid refundPaid, their balance increases by refundPaid (meaning store owes less).
                    // salesAdjustment changes the bill's NetAmount below, which the khata ledger
                    // reads, so it must move the balance too or the two disagree.
                    customer.Balance += netItemValueDifference + salesAdjustment - netCashTransaction;

                    // Extra cash the customer hands over during an exchange is real money
                    // received. Record it as a Payment (credit) so the khata ledger reconciles
                    // with Customer.Balance — the balance already nets this cash, but the ledger
                    // has no other record of it (only refunds paid out were tracked before).
                    if (extraReceived > 0)
                    {
                        db.Payments.Add(new Payment
                        {
                            CustomerId = customerId,
                            Amount     = extraReceived,
                            Date       = ret.Date,
                            Notes      = $"Extra received on {returnType}"
                        });
                    }
                }

                // Profit impact of THIS return, attributed to the RETURN's date (not the original
                // sale). We compare the profit on units still sold BEFORE vs AFTER this return; the
                // difference (plus this return's replacement profit and any manual adjustment) is
                // stored on the Return and summed by reports on the return date. The original
                // Sale.Profit is intentionally left untouched so the sale's own period keeps the
                // profit it booked — the reversal lands in the period the return happened.
                decimal profitBefore = 0;
                decimal profitAfter  = 0;
                foreach (var sItem in sale.Items)
                {
                    int alreadyReturnedQty = existingReturns.SelectMany(r => r.Items).Where(i => i.ProductId == sItem.ProductId).Sum(i => i.Quantity);
                    int currentReturnQty   = returnedItems.Where(i => i.ProductId == sItem.ProductId).Sum(i => i.Qty);
                    int soldBefore = sItem.Quantity - alreadyReturnedQty;
                    int soldAfter  = soldBefore - currentReturnQty;

                    decimal proportionalDiscount = sale.SubTotal > 0 ? (sItem.Total / sale.SubTotal) * sale.Discount : 0;
                    decimal finalSellingPrice    = sItem.Quantity > 0 ? (sItem.Total - proportionalDiscount) / sItem.Quantity : 0;
                    decimal unitProfit           = finalSellingPrice - sItem.PurchasePrice;

                    if (soldBefore > 0) profitBefore += unitProfit * soldBefore;
                    if (soldAfter  > 0) profitAfter  += unitProfit * soldAfter;
                }

                ret.ProfitImpact = (profitAfter - profitBefore) + replacementProfit + salesAdjustment;

                sale.SubTotal  += (replacementNet - returnedNet);
                sale.Tax       += (replacementTax - returnedTax);
                sale.NetAmount += (replacementTotal - returnedTotal) + salesAdjustment;
                sale.PaidAmount += (extraReceived - refundPaid);
                // Sale.Profit intentionally NOT changed here — see ret.ProfitImpact above.
                db.Sales.Update(sale);

                db.Returns.Add(ret);
                db.SaveChanges();
                transaction.Commit();

                var saved = db.Returns
                    .Include(r => r.Items).ThenInclude(i => i.Product)
                    .Include(r => r.ReplacementItems).ThenInclude(i => i.Product)
                    .Include(r => r.Customer)
                    .First(r => r.Id == ret.Id);

                return (true, "Return/Replacement processed successfully.", saved);
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                return (false, $"Error processing return: {ex.Message}", null);
            }
        }

        public List<ReturnItem> GetRecentReturnItems(int count = 50)
        {
            using var db = new AppDbContext();
            return db.ReturnItems
                .Include(i => i.Product)
                .Include(i => i.Return).ThenInclude(r => r.Customer)
                .OrderByDescending(i => i.Return!.Date)
                .Take(count)
                .ToList();
        }

        public List<Return> GetAll()
        {
            using var db = new AppDbContext();

            return db.Returns
                .Include(r => r.Sale)
                .Include(r => r.Customer)
                .Include(r => r.Items)
                    .ThenInclude(i => i.Product)
                .OrderByDescending(r => r.Date)
                .AsEnumerable()
                .ToList();
        }

        public (bool Success, string Message) ProcessManualRefund(Return model, decimal discountDeducted, List<(int ProductId, int Qty, decimal UnitPrice)> replacedItems, bool restockItems = true)
        {
            using var db = new AppDbContext();
            using var transaction = db.Database.BeginTransaction();

            try
            {
                // Each manual refund gets its OWN adjustment sale so figures never accumulate
                // into a single ever-growing negative row (which corrupted sales aggregates).
                var dummySale = new Sale { InvoiceNo = $"MREF-{DateTime.Now:yyMMddHHmmssfff}", CustomerId = 1, UserId = 1, Date = DateTime.Now };
                db.Sales.Add(dummySale);
                db.SaveChanges();

                model.SaleId = dummySale.Id;

                db.Returns.Add(model);

                decimal returnedTotal = 0;
                decimal returnedProfit = 0;

                foreach (var item in model.Items)
                {
                    var product = db.Products.Find(item.ProductId);
                    if (product != null)
                    {
                        if (restockItems)
                        {
                            product.Quantity   += item.Quantity; // Increase stock
                            product.StockUnits  = product.Quantity; // keep in sync
                        }
                        returnedTotal += item.Total;
                        returnedProfit += (item.UnitPrice - product.PurchasePrice) * item.Quantity;
                    }
                }

                dummySale.SubTotal -= returnedTotal;
                dummySale.NetAmount -= returnedTotal;
                dummySale.PaidAmount -= returnedTotal;
                dummySale.Profit -= returnedProfit;
                db.Sales.Update(dummySale);

                decimal replacementTotal = 0;
                decimal replacementProfit = 0;

                if (replacedItems != null && replacedItems.Any())
                {
                    var replacementSale = new Sale
                    {
                        InvoiceNo = $"REP-{DateTime.Now:yyMMddHHmmss}",
                        CustomerId = 1, // Default Walk-in
                        UserId = 1,     // Fallback to default Admin/User ID
                        Date = DateTime.Now
                    };

                    foreach (var repl in replacedItems)
                    {
                        var product = db.Products.Find(repl.ProductId);
                        decimal itemPurchasePrice = 0;

                        if (product != null)
                        {
                            int availRepl = product.StockUnits > 0 ? product.StockUnits : product.Quantity;
                            if (availRepl < repl.Qty)
                                throw new Exception($"Insufficient stock for replacement product {product.Name}");

                            product.Quantity   -= repl.Qty;
                            product.StockUnits  = product.Quantity;
                            itemPurchasePrice = product.PurchasePrice;
                        }

                        decimal lineTotal = repl.Qty * repl.UnitPrice;
                        replacementTotal += lineTotal;
                        replacementProfit += (repl.UnitPrice - itemPurchasePrice) * repl.Qty;

                        replacementSale.Items.Add(new SaleItem
                        {
                            ProductId = repl.ProductId,
                            Quantity = repl.Qty,
                            UnitPrice = repl.UnitPrice,
                            PurchasePrice = itemPurchasePrice,
                            Total = lineTotal
                        });
                    }

                    replacementSale.SubTotal = replacementTotal;
                    replacementSale.NetAmount = replacementTotal;
                    replacementSale.PaidAmount = replacementTotal;
                    replacementSale.Profit = replacementProfit;

                    db.Sales.Add(replacementSale);
                }

                model.ReplaceAmount = replacementTotal;

                db.SaveChanges();
                transaction.Commit();
                return (true, "Manual refund processed successfully.");
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                return (false, $"Failed to process manual refund: {ex.Message}");
            }
        }

        public List<Return> GetByDateRange(DateTime from, DateTime to)
        {
            using var db = new AppDbContext();

            return db.Returns
                .Include(r => r.Sale)
                .Include(r => r.Customer)
                .Include(r => r.Items)
                    .ThenInclude(i => i.Product)
                .Where(r => r.Date >= from && r.Date <= to)
                .OrderByDescending(r => r.Date)
                .AsEnumerable()
                .ToList();
        }

        public decimal GetRefundTotal(DateTime from, DateTime to)
        {
            using var db = new AppDbContext();

            return db.Returns
                .Where(r => r.Date >= from && r.Date <= to)
                .Select(r => r.RefundAmount)
                .AsEnumerable()
                .Sum();
        }

        public (bool Success, string Message, Return? Return) ProcessDirectReturn(
            int customerId, 
            List<(int ProductId, int Qty, decimal UnitPrice)> returnedItems, 
            List<(int ProductId, int Qty, decimal UnitPrice)> replacedItems,
            decimal refundPaid,
            decimal extraReceived,
            decimal salesAdjustment,
            string returnType,
            string? notes = null,
            string? originalInvoiceNo = null,
            bool restockItems = true)
        {
            using var db = new AppDbContext();
            using var transaction = db.Database.BeginTransaction();

            try
            {
                var customer = db.Customers.Find(customerId);

                Sale? linkedSale = null;

                // Only link to a REAL sale when the caller supplies a matching invoice number.
                if (!string.IsNullOrWhiteSpace(originalInvoiceNo))
                {
                    linkedSale = db.Sales.FirstOrDefault(s => s.InvoiceNo == originalInvoiceNo.Trim());
                }

                if (linkedSale != null)
                {
                    if (linkedSale.CustomerId != customerId)
                        return (false, $"Invoice {linkedSale.InvoiceNo} belongs to another customer.", null);
                    var soldItems = db.SaleItems.Where(i => i.SaleId == linkedSale.Id).ToList();
                    var returnedBefore = db.Returns.Where(r => r.SaleId == linkedSale.Id)
                        .SelectMany(r => r.Items).ToList();
                    foreach (var item in returnedItems)
                    {
                        int sold = soldItems.Where(i => i.ProductId == item.ProductId).Sum(i => i.TotalUnits > 0 ? i.TotalUnits : i.Quantity);
                        if (sold == 0)
                            return (false, $"Product ID {item.ProductId} is not on invoice {linkedSale.InvoiceNo}.", null);
                        int already = returnedBefore.Where(i => i.ProductId == item.ProductId).Sum(i => i.Quantity);
                        if (item.Qty + already > sold)
                            return (false, $"Only {sold - already} unit(s) of product ID {item.ProductId} are left to return on {linkedSale.InvoiceNo}.", null);
                    }
                }

                if (linkedSale == null)
                {
                    // No original invoice supplied/matched. Post the return to a DEDICATED
                    // adjustment sale so its figures are isolated — previously this picked a
                    // random existing sale and corrupted that unrelated sale's totals.
                    linkedSale = new Sale { InvoiceNo = $"DRET-{DateTime.Now:yyMMddHHmmssfff}", CustomerId = customerId, UserId = 1, Date = DateTime.Now };
                    db.Sales.Add(linkedSale);
                    db.SaveChanges();
                }

                var ret = new Return
                {
                    SaleId = linkedSale.Id,
                    CustomerId = customerId,
                    Date = DateTime.Now,
                    Notes = string.IsNullOrWhiteSpace(notes) ? $"Direct POS {returnType}" : notes,
                    ReturnType = returnType,
                    Items = new List<ReturnItem>(),
                    ReplacementItems = new List<ReplacementItem>()
                };

                decimal returnedTotal = 0;
                decimal returnedProfit = 0;
                foreach (var item in returnedItems)
                {
                    decimal lineTotal = item.Qty * item.UnitPrice;
                    returnedTotal += lineTotal;

                    ret.Items.Add(new ReturnItem { ProductId = item.ProductId, Quantity = item.Qty, UnitPrice = item.UnitPrice, Total = lineTotal });

                    var product = db.Products.Find(item.ProductId);
                    if (product != null)
                    {
                        if (restockItems)
                        {
                            int cur = product.StockUnits > 0 ? product.StockUnits : product.Quantity;
                            product.StockUnits = cur + item.Qty;
                            product.Quantity   = product.StockUnits; // keep in sync
                        }
                        returnedProfit += (item.UnitPrice - product.PurchasePrice) * item.Qty;
                    }
                }

                decimal replacementTotal = 0;
                decimal replacementProfit = 0;
                Sale? replacementSale = null;

                if (replacedItems.Any())
                {
                    replacementSale = new Sale
                    {
                        InvoiceNo = $"REP-{DateTime.Now:yyMMddHHmmss}",
                        CustomerId = customerId,
                        UserId = 1,
                        Date = DateTime.Now
                    };
                }

                foreach (var item in replacedItems)
                {
                    var product = db.Products.Find(item.ProductId);
                    if (product == null) return (false, $"Replacement product ID {item.ProductId} not found.", null);
                    int availDirect = product.StockUnits > 0 ? product.StockUnits : product.Quantity;
                    if (availDirect < item.Qty) return (false, $"Insufficient stock for {product.Name}.", null);

                    decimal lineTotal = item.Qty * item.UnitPrice;
                    replacementTotal += lineTotal;
                    replacementProfit += (item.UnitPrice - product.PurchasePrice) * item.Qty;

                    ret.ReplacementItems.Add(new ReplacementItem { ProductId = item.ProductId, Quantity = item.Qty, UnitPrice = item.UnitPrice, Total = lineTotal });
                    product.Quantity  -= item.Qty;
                    product.StockUnits = product.Quantity; // keep in sync

                    if (replacementSale != null)
                    {
                        replacementSale.Items.Add(new SaleItem
                        {
                            ProductId = item.ProductId,
                            Quantity = item.Qty,
                            UnitPrice = item.UnitPrice,
                            PurchasePrice = product.PurchasePrice,
                            Total = lineTotal
                        });
                    }
                }

                // Tax: returned goods give back the invoice's tax (today's setting when no
                // invoice was given); replacements are a new sale taxed at today's setting.
                // A dedicated DRET- adjustment sale has no tax of its own, so judge it as "no invoice".
                bool realInvoice = linkedSale != null && !linkedSale.InvoiceNo.StartsWith("DRET-");
                var tax = DirectReturnTax(realInvoice ? linkedSale : null, returnedTotal, replacementTotal);
                decimal returnedNet = returnedTotal;
                returnedTotal    += tax.ReturnedTax;
                replacementTotal += tax.ReplacementTax;

                if (linkedSale != null)
                {
                    linkedSale.SubTotal -= returnedNet;
                    linkedSale.Tax      -= tax.ReturnedTax;
                    linkedSale.NetAmount += (-returnedTotal + salesAdjustment);
                    // Only cash that actually changes hands moves what was paid on the bill;
                    // taking the goods' value off left a returned credit sale still fully due.
                    linkedSale.PaidAmount += (extraReceived - refundPaid);
                    if (linkedSale.NetAmount >= 0)
                        linkedSale.PaidAmount = Math.Clamp(linkedSale.PaidAmount, 0m, linkedSale.NetAmount);
                    linkedSale.Profit += (-returnedProfit + salesAdjustment);
                    db.Sales.Update(linkedSale);
                }

                if (replacementSale != null)
                {
                    replacementSale.SubTotal = replacementTotal - tax.ReplacementTax;
                    replacementSale.Tax = tax.ReplacementTax;
                    replacementSale.NetAmount = replacementTotal;
                    replacementSale.PaidAmount = replacementTotal;
                    replacementSale.Profit = replacementProfit;
                    db.Sales.Add(replacementSale);
                }

                ret.TotalAmount = returnedTotal;
                ret.ReplaceAmount = replacementTotal;
                ret.Tax = tax.ReturnedTax;
                ret.ReplaceTax = tax.ReplacementTax;
                ret.RefundAmount = refundPaid;

                if (customer != null && !customer.IsWalkIn)
                {
                    // The net financial impact on the customer's balance.
                    // Positive value means customer owes more, negative means customer owes less (or store owes customer).
                    // (replacementTotal - returnedTotal) is the net value of items exchanged.
                    // If positive, customer owes this amount. If negative, store owes this amount.
                    // extraReceived is cash paid by customer, reduces what they owe.
                    // refundPaid is cash given to customer, increases what store owes (or reduces what customer owes).
                    decimal netItemValueDifference = replacementTotal - returnedTotal;
                    decimal netCashTransaction = extraReceived - refundPaid; // Positive if customer paid, negative if customer received.
                    
                    // The customer's balance should reflect the net item value difference minus any cash transaction.
                    // If netItemValueDifference is positive (customer owes), and customer paid extraReceived, their balance decreases by extraReceived.
                    // If netItemValueDifference is negative (store owes), and store paid refundPaid, their balance increases by refundPaid (meaning store owes less).
                    // salesAdjustment changes the bill's NetAmount below, which the khata ledger
                    // reads, so it must move the balance too or the two disagree.
                    customer.Balance += netItemValueDifference + salesAdjustment - netCashTransaction;

                    // Extra cash the customer hands over during an exchange is real money
                    // received. Record it as a Payment (credit) so the khata ledger reconciles
                    // with Customer.Balance — the balance already nets this cash, but the ledger
                    // has no other record of it (only refunds paid out were tracked before).
                    if (extraReceived > 0)
                    {
                        db.Payments.Add(new Payment
                        {
                            CustomerId = customerId,
                            Amount     = extraReceived,
                            Date       = ret.Date,
                            Notes      = $"Extra received on {returnType}"
                        });
                    }
                }

                db.Returns.Add(ret);
                db.SaveChanges();
                transaction.Commit();

                var saved = db.Returns
                    .Include(r => r.Items).ThenInclude(i => i.Product)
                    .Include(r => r.ReplacementItems).ThenInclude(i => i.Product)
                    .Include(r => r.Customer)
                    .First(r => r.Id == ret.Id);

                return (true, $"{returnType} processed successfully.", saved);
            }
            catch (Exception ex)
            {
                transaction.Rollback();
                return (false, $"Error: {ex.Message}", null);
            }
        }
    }
}