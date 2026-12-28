using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HSMServer.Authentication;
using HSMServer.Core.Model;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Model.AccessKeysViewModels;
using HSMServer.Model.Authentication;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using User = HSMServer.Model.Authentication.User;

namespace HSMServer.Core.Tests.Views
{
    // #2213: the access key form offered "All products". Such a key (a master key) is stored and listed
    // as active, and the server refuses it in every request. The form no longer offers it, and the keys
    // made before are marked unusable where an admin meets them: in the list and in the edit dialog.
    public class AccessKeyViewsTests
    {
        private readonly User _admin = new("admin") { IsAdmin = true };

        private readonly ProductModel _product = NewProduct("payroll");
        private readonly ProductModel _otherProduct = NewProduct("shop");

        private readonly AccessKeyModel _masterKey =
            new(EntitiesFactory.BuildAccessKeyEntity(name: "grafana", productId: Guid.Empty.ToString()));


        private static ProductModel NewProduct(string name) =>
            new(EntitiesFactory.BuildProductEntity(name: name) with { Id = Guid.NewGuid().ToString() });


        [Fact]
        public async Task AdminDialog_OffersNoAllProducts_AndChoosesNoProductByItself()
        {
            // The dialog of Configuration → Access keys → Add key: every product, none chosen yet.
            // Before, it opened on "All products", and Save on that made a key for nothing.
            var form = new EditAccessKeyViewModel { Products = [_product, _otherProduct], ReturnType = AccessKeyReturnType.Table };

            var html = await Render("~/Views/AccessKeys/_NewAccessKey.cshtml", form);

            Assert.DoesNotContain("All products", html);
            AssertSelected(html, "Choose a product");
            AssertNotSelected(html, "payroll");
            AssertNotSelected(html, "shop");
        }

        [Fact]
        public async Task AdminDialog_WithASingleProduct_KeepsItChoosable()
        {
            // A disabled select posts nothing, and this dialog carries no hidden product input: with
            // one product on the server the admin would never get past "Product is required.".
            var form = new EditAccessKeyViewModel { Products = [_product], ReturnType = AccessKeyReturnType.Table };

            var html = await Render("~/Views/AccessKeys/_NewAccessKey.cshtml", form);

            Assert.DoesNotContain("disabled", Select(html));
            AssertSelected(html, "Choose a product");
            AssertNotSelected(html, "payroll");
        }

        [Fact]
        public async Task AdminDialog_ShowsTheRefusalUnderTheProduct()
        {
            // The action answers a form without a product with the dialog and the error on the field.
            var form = new EditAccessKeyViewModel { Products = [_product], ReturnType = AccessKeyReturnType.Table };

            var html = await Render("~/Views/AccessKeys/_NewAccessKey.cshtml", form, data =>
                data.ModelState.AddModelError(nameof(EditAccessKeyViewModel.SelectedProductId), "Product is required."));

            Assert.Contains("field-validation-error", html);
            Assert.Contains("Product is required.", html);
        }

        [Fact]
        public async Task ProductDialog_OffersThatProductOnly()
        {
            // The dialog opened from a product's settings: the product is the dialog's, already chosen
            // and carried by a hidden input, so the select is disabled and only shows it.
            var form = new EditAccessKeyViewModel { Products = [_product], SelectedProductId = _product.Id };

            var html = await Render("~/Views/AccessKeys/_NewAccessKey.cshtml", form);

            Assert.Contains("disabled", Select(html));
            Assert.DoesNotContain("All products", html);
            Assert.DoesNotContain("Choose a product", html);
            AssertSelected(html, "payroll");
        }

        [Fact]
        public async Task EditDialog_OfAStoredMasterKey_SaysItIsUnusable()
        {
            var form = new EditAccessKeyViewModel(_masterKey).ToMasterModify(false);

            var html = await Render("~/Views/AccessKeys/_NewAccessKey.cshtml", form);

            Assert.Contains(AccessKeyViewModel.UnusableMessage, html);
            Assert.DoesNotContain("Choose a product", html);
        }

        [Fact]
        public async Task EditDialog_OfAProductKey_SaysNothingAboutUnusable()
        {
            var key = new AccessKeyModel(EntitiesFactory.BuildAccessKeyEntity(name: "billing", productId: _product.Id.ToString()));
            var form = new EditAccessKeyViewModel(key).ToModify(_product, false);

            var html = await Render("~/Views/AccessKeys/_NewAccessKey.cshtml", form);

            Assert.DoesNotContain(AccessKeyViewModel.UnusableMessage, html);
        }

        [Fact]
        public async Task List_MarksAStoredMasterKeyAsUnusable_NotAsActive()
        {
            // The master key is active and never expires, and the list used to say so.
            var model = new AccessKeyTableViewModel { FullTable = true, Keys = [new AccessKeyViewModel(_masterKey, null, _masterKey.AuthorId)] };

            var html = await Render("~/Views/AccessKeys/_AllAccessKeys.cshtml", model);

            Assert.Contains("Unusable", html);
            Assert.Contains(AccessKeyViewModel.UnusableMessage, html);
            Assert.DoesNotContain("key-icon-active", html);
        }

        [Fact]
        public async Task List_ShowsAProductKeyByItsState()
        {
            var key = new AccessKeyModel(EntitiesFactory.BuildAccessKeyEntity(name: "billing", productId: _product.Id.ToString()));

            var model = new AccessKeyTableViewModel { FullTable = true, Keys = [new AccessKeyViewModel(key, null, key.AuthorId)] };

            var html = await Render("~/Views/AccessKeys/_AllAccessKeys.cshtml", model);

            Assert.Contains("key-icon-active", html);
            Assert.DoesNotContain("Unusable", html);
        }


        private Task<string> Render(string view, object model, Action<ViewDataDictionary> viewData = null) =>
            ViewRenderer.RenderAsync(view, model, _admin, services => services.AddSingleton(new Mock<IUserManager>().Object), viewData);

        // The product select: the first one of the form (the second is the expiration).
        private static string Select(string html) =>
            Match(html, "<select[^>]*>", "select");

        private static string Option(string html, string text) =>
            Match(html, $"<option[^>]*>{Regex.Escape(text)}</option>", $"option '{text}'");

        private static string Match(string html, string pattern, string what)
        {
            var match = Regex.Match(html, pattern);

            Assert.True(match.Success, $"no {what} in the page");
            return match.Value;
        }

        private static void AssertSelected(string html, string text) =>
            Assert.Contains("selected=\"selected\"", Option(html, text));

        private static void AssertNotSelected(string html, string text) =>
            Assert.DoesNotContain("selected=\"selected\"", Option(html, text));
    }
}
