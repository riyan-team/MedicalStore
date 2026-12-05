using System.Windows;
using MedicalStore.BLL.Services;
using MedicalStore.Common.Constants;
using MedicalStore.DAL.Entities;

namespace MedicalStore.Views
{
    public partial class ProductDialog : Window
    {
        public Product Product { get; private set; }
        private readonly ProductService _productService = new();
        private readonly SupplierService _supplierService = new();

        public ProductDialog(Product? product = null)
        {
            InitializeComponent();
            LoadCategories();
            LoadSuppliers();
            txtSalePrice.TextChanged += SalePrice_Changed;
            txtQuantity.TextChanged  += Quantity_Changed;

            if (product != null)
            {
                Product = product;
                lblTitle.Text = "Edit Product";
                PopulateFields();
            }
            else
            {
                Product = new Product();
            }
        }

        private void LoadCategories()
        {
            cmbCategory.ItemsSource = _productService.GetCategories();
            if (cmbCategory.Items.Count > 0 && cmbCategory.SelectedIndex == -1)
                cmbCategory.SelectedIndex = 0;
        }

        private void LoadSuppliers()
        {
            cmbSupplier.ItemsSource = _supplierService.GetAll();
            if (cmbSupplier.Items.Count > 0 && cmbSupplier.SelectedIndex == -1)
                cmbSupplier.SelectedIndex = 0;
        }

        private void PopulateFields()
        {
            _syncing = true;
            try { FillFields(); }
            finally { _syncing = false; }
            RefreshUnitPriceDisplay();
        }

        private void FillFields()
        {
            txtName.Text = Product.Name;
            cmbCategory.SelectedValue = Product.CategoryId;
            cmbSupplier.SelectedValue = Product.SupplierId;
            txtCompany.Text = Product.Company;
            txtBatchNo.Text = Product.BatchNo;
            txtBarcode.Text = Product.Barcode;
            txtPurchasePrice.Text = Product.PurchasePrice.ToString();
            txtSalePrice.Text = Product.SalePrice.ToString();
            txtQuantity.Text = Product.Quantity.ToString();
            txtMinStock.Text = Product.MinStockLevel.ToString();
            dpManufDate.SelectedDate = Product.ManufDate;
            dpExpiryDate.SelectedDate = Product.ExpiryDate;

            // Pack-unit fields
            txtUnitsPerPack.Text = Product.UnitsPerPack.ToString();
            txtPackPrice.Text    = Product.PackPrice.ToString();
            if (Product.UnitsPerPack > 0 && Product.StockUnits > 0)
            {
                txtNoOfPacks.Text = (Product.StockUnits / Product.UnitsPerPack).ToString();
                _looseUnits = Product.StockUnits % Product.UnitsPerPack;
            }
            UpdateStockDisplay();
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(txtName.Text))
            {
                MessageBox.Show("Product name is required.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            decimal.TryParse(txtSalePrice.Text, out var salePriceTyped);
            decimal.TryParse(txtPackPrice.Text, out var packPriceTyped);
            if (salePriceTyped <= 0 && packPriceTyped <= 0)
            {
                MessageBox.Show("Enter the Sale Price of one unit (tablet / capsule / bottle), or the Pack Sale Price.\n\n" +
                                "Without a sale price this medicine comes to Rs 0 on the bill.",
                                "Sale price needed", MessageBoxButton.OK, MessageBoxImage.Warning);
                txtSalePrice.Focus();
                return;
            }
            if (salePriceTyped <= 0) txtSalePrice.Text = Math.Round(packPriceTyped / UnitsPerPackTyped, 2, MidpointRounding.AwayFromZero).ToString("0.##");

            if (dpManufDate.SelectedDate.HasValue && dpExpiryDate.SelectedDate.HasValue)
            {
                if (dpManufDate.SelectedDate.Value >= dpExpiryDate.SelectedDate.Value)
                {
                    MessageBox.Show("Manufacturer date must be prior to the Expiry date.", "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            Product.Name       = txtName.Text.Trim();
            Product.CategoryId = (int)(cmbCategory.SelectedValue ?? 1);
            Product.SupplierId = (int)(cmbSupplier.SelectedValue ?? 1);
            Product.Company    = txtCompany.Text.Trim();
            Product.BatchNo    = txtBatchNo.Text.Trim();
            Product.Barcode    = string.IsNullOrWhiteSpace(txtBarcode.Text) ? null : txtBarcode.Text.Trim();

            if (decimal.TryParse(txtPurchasePrice.Text, out var pp)) Product.PurchasePrice = pp;
            if (decimal.TryParse(txtSalePrice.Text,     out var sp)) Product.SalePrice     = sp;
            if (int.TryParse(txtQuantity.Text,  out var qty)) Product.Quantity     = qty;
            if (int.TryParse(txtMinStock.Text,  out var ms))  Product.MinStockLevel = ms;

            Product.ManufDate  = dpManufDate.SelectedDate;
            Product.ExpiryDate = dpExpiryDate.SelectedDate;

            // Pack-unit fields
            if (int.TryParse(txtUnitsPerPack.Text, out var upp) && upp > 0)
                Product.UnitsPerPack = upp;
            else
                Product.UnitsPerPack = 1;

            if (decimal.TryParse(txtPackPrice.Text, out var packP))
                Product.PackPrice = packP;

            // Auto-derive UnitPrice
            Product.UnitPrice = Product.UnitsPerPack > 0
                ? Product.PackPrice / Product.UnitsPerPack
                : Product.PackPrice;

            // StockUnits = Quantity
            Product.StockUnits = Product.Quantity;

            DialogResult = true;
            Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void Window_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (e.ChangedButton == System.Windows.Input.MouseButton.Left)
                this.DragMove();
        }

        private void NumberValidation(object sender, System.Windows.Input.TextCompositionEventArgs e)
        {
            e.Handled = !System.Text.RegularExpressions.Regex.IsMatch(e.Text, "^[0-9.]+$");
        }

        // Set while one box is filling in another, so the boxes never chase each other.
        private bool _syncing;
        // Loose units beyond whole packs; kept when the pack count is edited.
        private int _looseUnits;

        private int UnitsPerPackTyped =>
            int.TryParse(txtUnitsPerPack?.Text, out int upp) && upp > 0 ? upp : 1;

        /// <summary>Pack price, units per pack or number of packs changed.</summary>
        private void PackPricing_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (_syncing) return;
            RefreshUnitPriceDisplay(sender as System.Windows.Controls.TextBox);
        }

        /// <summary>
        /// PACK PRICE is what the shop SELLS one pack (strip, box, bottle) for - the price printed
        /// on it. The sale price of one unit follows from it: Rs 30 a strip of 10 = Rs 3 a tablet.
        /// It used to be treated as the purchase cost and overwrote Purchase Price, while Sale
        /// Price could stay empty - and an item with no sale price came to Rs 0 on the bill.
        /// </summary>
        private void RefreshUnitPriceDisplay(System.Windows.Controls.TextBox? changed = null)
        {
            if (txtUnitsPerPack == null || txtPackPrice == null || txtUnitPriceDisplay == null || txtNoOfPacks == null || txtQuantity == null || txtSalePrice == null) return;

            _syncing = true;
            try
            {
                int upp = UnitsPerPackTyped;
                if (decimal.TryParse(txtPackPrice.Text, out decimal packP) && packP > 0)
                {
                    decimal unitP = Math.Round(packP / upp, 2, MidpointRounding.AwayFromZero);
                    txtUnitPriceDisplay.Text = unitP.ToString("0.00");
                    if (changed == txtPackPrice || changed == txtUnitsPerPack)
                        txtSalePrice.Text = unitP.ToString("0.##");
                }
                else if (decimal.TryParse(txtSalePrice.Text, out decimal sp) && sp > 0)
                {
                    txtUnitPriceDisplay.Text = sp.ToString("0.00");
                    if (changed == txtUnitsPerPack) txtPackPrice.Text = (sp * upp).ToString("0.##");
                }
                else
                {
                    txtUnitPriceDisplay.Text = "";
                }

                if ((changed == txtNoOfPacks || changed == txtUnitsPerPack) &&
                    int.TryParse(txtNoOfPacks.Text, out int numPacks))
                {
                    txtQuantity.Text = (numPacks * upp + _looseUnits).ToString();
                }
            }
            finally { _syncing = false; }
        }

        /// <summary>Typing the sale price of one unit fills in the pack price.</summary>
        private void SalePrice_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (_syncing) return;
            _syncing = true;
            try
            {
                if (decimal.TryParse(txtSalePrice.Text, out var sp) && sp > 0)
                {
                    txtPackPrice.Text = (sp * UnitsPerPackTyped).ToString("0.##");
                    txtUnitPriceDisplay.Text = sp.ToString("0.00");
                }
            }
            finally { _syncing = false; }
        }

        /// <summary>Typing the stock in units keeps the pack count beside it right.</summary>
        private void Quantity_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (_syncing) return;
            _syncing = true;
            try
            {
                int upp = UnitsPerPackTyped;
                if (int.TryParse(txtQuantity.Text, out int qty) && qty >= 0)
                {
                    _looseUnits = qty % upp;
                    txtNoOfPacks.Text = upp > 1 ? (qty / upp).ToString() : "";
                }
            }
            finally { _syncing = false; }
        }

        private void UpdateStockDisplay()
        {
            if (lblStockDisplay == null) return;

            int stockUnits  = Product.StockUnits > 0 ? Product.StockUnits : Product.Quantity;
            int unitsPerPack = Product.UnitsPerPack > 1 ? Product.UnitsPerPack : 1;

            if (unitsPerPack > 1)
            {
                int packs = stockUnits / unitsPerPack;
                int loose = stockUnits % unitsPerPack;
                lblStockDisplay.Text = $"Current Stock: {stockUnits} units = {packs} packs + {loose} loose units";
            }
            else
            {
                lblStockDisplay.Text = $"Current Stock: {stockUnits} units";
            }
        }

        private void AddCategory_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new InputDialog("Add Category", "Enter Category Name:");
            if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.Answer))
            {
                using var db = new DAL.AppDbContext();
                var category = new Category { Name = dialog.Answer };
                db.Categories.Add(category);
                db.SaveChanges();
                LoadCategories();
                cmbCategory.SelectedValue = category.Id;
            }
        }

        private void DeleteCategory_Click(object sender, RoutedEventArgs e)
        {
            if (cmbCategory.SelectedItem is Category category)
            {
                using var db = new DAL.AppDbContext();
                bool hasProducts = db.Products.Any(p => p.CategoryId == category.Id);

                if (hasProducts)
                {
                    MessageBox.Show($"Cannot delete '{category.Name}' because it is assigned to existing products.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                if (MessageBox.Show($"Are you sure you want to permanently delete category '{category.Name}'?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
                {
                    var catToDelete = db.Categories.Find(category.Id);
                    if (catToDelete != null)
                    {
                        db.Categories.Remove(catToDelete);
                        db.SaveChanges();
                        LoadCategories();
                    }
                }
            }
        }

        private void AddSupplier_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SupplierDialog(null);
            if (dialog.ShowDialog() == true)
            {
                var result = _supplierService.Create(dialog.Supplier);
                if (result.Success)
                {
                    LoadSuppliers();
                    cmbSupplier.SelectedValue = dialog.Supplier.Id;
                }
                else
                {
                    MessageBox.Show(result.Message, "Error");
                }
            }
        }
    }
}
