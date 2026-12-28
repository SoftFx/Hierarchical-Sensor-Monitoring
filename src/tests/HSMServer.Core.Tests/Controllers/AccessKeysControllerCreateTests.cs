using System;
using System.Collections.Generic;
using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Core.Cache;
using HSMServer.Core.Model;
using HSMServer.Core.Tests.Infrastructure;
using HSMServer.Folders;
using HSMServer.Model.AccessKeysViewModels;
using HSMServer.Model.Authentication;
using HSMServer.Model.TreeViewModel;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // /AccessKeys/NewAccessKey (POST) issues a key for ONE product (#2213). "All products" is gone
    // from the form, and a new key posted without a product is not made: it would be stored, listed
    // as active, and refused by the server in every request. Each request goes through the filters
    // declared on the action (DeclaredFilters) and then the action, as MVC runs it.
    public class AccessKeysControllerCreateTests
    {
        private delegate void OutProductCallback(Guid id, out ProductModel product);

        private const string KeyName = "billing-server-1";

        private readonly Mock<ITreeValuesCache> _cache = new();
        private readonly Mock<IFolderManager> _folderManager = new();
        private readonly Mock<IUserManager> _userManager = new();

        private readonly ProductModel _product = NewProduct("product");
        private readonly ProductModel _otherProduct = NewProduct("other");

        private readonly TreeViewModel _tree;


        public AccessKeysControllerCreateTests()
        {
            foreach (var product in new[] { _product, _otherProduct })
                _cache.Setup(c => c.TryGetProduct(product.Id, out It.Ref<ProductModel>.IsAny))
                    .Callback(new OutProductCallback((Guid _, out ProductModel p) => p = product))
                    .Returns(true);

            _cache.Setup(c => c.GetProducts()).Returns(new List<ProductModel> { _product, _otherProduct });
            _cache.Setup(c => c.GetMasterKeys()).Returns(new List<AccessKeyModel>());
            _userManager.Setup(u => u.GetUsers(It.IsAny<Func<User, bool>>())).Returns(new List<User>());

            _tree = new TreeViewModel(_cache.Object, _folderManager.Object, _userManager.Object);
        }


        private static ProductModel NewProduct(string name) =>
            new(EntitiesFactory.BuildProductEntity(name: name) with { Id = Guid.NewGuid().ToString() });

        private static User Admin() => new("admin") { IsAdmin = true };

        private static User ManagerOf(ProductModel product) =>
            new("someone") { ProductsRoles = { (product.Id, ProductRoleEnum.ProductManager) } };

        // The form as the page posts it: no key id, a product id and a name. The permissions and the
        // expiration play no part in what is tested here.
        private static EditAccessKeyViewModel Form(Guid productId) =>
            new()
            {
                SelectedProductId = productId,
                DisplayName = KeyName,
                CanSendSensorData = true,
            };

        // The form is posted by jQuery: the role filters answer a refusal with 403, not a redirect.
        private AccessKeysController CreateController(User user)
        {
            var http = new DefaultHttpContext { User = user };
            http.Request.Headers["X-Requested-With"] = "XMLHttpRequest";

            return new AccessKeysController(_cache.Object, _userManager.Object, _tree)
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            };
        }

        private IActionResult Post(User user, EditAccessKeyViewModel form)
        {
            var controller = CreateController(user);

            return DeclaredFilters.Refusal(controller, nameof(AccessKeysController.NewAccessKey), form)
                ?? controller.NewAccessKey(form);
        }

        private void VerifyNothingAdded() =>
            _cache.Verify(c => c.AddAccessKey(It.IsAny<AccessKeyModel>()), Times.Never);

        private void VerifyAddedFor(ProductModel product, User author) =>
            _cache.Verify(c => c.AddAccessKey(It.Is<AccessKeyModel>(k =>
                k.ProductId == product.Id && k.DisplayName == KeyName && k.AuthorId == author.Id)), Times.Once);


        [Fact]
        public void Admin_CreatesAKeyForTheChosenProduct()
        {
            // The admin's dialog of Configuration → Access keys answers with the whole list.
            var admin = Admin();
            var form = Form(_otherProduct.Id);
            form.ReturnType = AccessKeyReturnType.Table;

            var result = Post(admin, form);

            Assert.Equal("_AllAccessKeys", Assert.IsType<PartialViewResult>(result).ViewName);
            VerifyAddedFor(_otherProduct, admin);
        }

        [Fact]
        public void ManagerOfTheProduct_CreatesAKeyForIt()
        {
            var manager = ManagerOf(_product);
            var form = Form(_product.Id);
            form.ReturnType = AccessKeyReturnType.Modal;

            var result = Post(manager, form);

            Assert.Equal("_ProductAccessKeys", Assert.IsType<PartialViewResult>(result).ViewName);
            VerifyAddedFor(_product, manager);
        }

        [Fact]
        public void Admin_PostingNoProduct_IsRefused_AndNothingIsAdded()
        {
            // What the form used to post for "All products": a master key, stored and never accepted.
            var form = Form(Guid.Empty);
            form.ReturnType = AccessKeyReturnType.Table;
            var controller = CreateController(Admin());

            var result = controller.NewAccessKey(form);

            // The dialog again, with every product to choose from and the reason under the field.
            var view = Assert.IsType<PartialViewResult>(result);
            var model = Assert.IsType<EditAccessKeyViewModel>(view.Model);
            Assert.Equal("_NewAccessKey", view.ViewName);
            Assert.False(model.IsModify);
            Assert.Equal(2, model.Products.Count);
            Assert.Equal("Product is required.", Assert.Single(controller.ModelState[nameof(EditAccessKeyViewModel.SelectedProductId)].Errors).ErrorMessage);
            VerifyNothingAdded();
        }

        [Fact]
        public void ManagerPostingNoProduct_IsRefusedByTheRole_AndNothingIsAdded()
        {
            // A role is held per product, and an empty product id has none: only an admin reaches
            // the action with it.
            var result = Post(ManagerOf(_product), Form(Guid.Empty));

            Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(result).StatusCode);
            VerifyNothingAdded();
        }

        [Fact]
        public void ManagerOfAnotherProduct_Gets403_AndNothingIsAdded()
        {
            var result = Post(ManagerOf(_product), Form(_otherProduct.Id));

            Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(result).StatusCode);
            VerifyNothingAdded();
        }
    }
}
