using HSMServer.Core.Cache;
using HSMServer.Core.Model;
using HSMServer.Filters.ProductRoleFilters;
using HSMServer.Model.AccessKeysViewModels;
using HSMServer.Model.Authentication;
using HSMServer.Model.TreeViewModel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Collections.Generic;
using System.Linq;
using HSMServer.Attributes;
using HSMServer.Authentication;
using HSMServer.Extensions;

namespace HSMServer.Controllers
{
    [Authorize]
    public class AccessKeysController : BaseController
    {
        private const string ProductNotSelected = "Product is required.";

        private readonly TreeViewModel _treeViewModel;

        internal ITreeValuesCache TreeValuesCache { get; }


        public AccessKeysController(ITreeValuesCache treeValuesCache, IUserManager userManager, TreeViewModel treeViewModel) : base(userManager)
        {
            TreeValuesCache = treeValuesCache;
            _treeViewModel = treeViewModel;
        }

        public IActionResult Index() => View(GenerateFullViewModel());

        [HttpGet]
        public IActionResult SearchKeyResult(string searchKey)
        {
            searchKey ??= string.Empty;
            return PartialView("_AllAccessKeys", GenerateFullViewModel(searchKey));
        }

        [HttpGet]
        public IActionResult AvailableAccessKeys() => PartialView("_AllAccessKeys", GenerateFullViewModel());

        // The key list of one product, opened from the tree ("Access keys") for a product the user sees.
        // An unknown id and a product the user has no role on answer the same 404.
        [HttpGet]
        public IActionResult AccessKeysForProduct(string productId) =>
            _treeViewModel.Nodes.TryGetValue(productId.ToGuid(), out var node) && UserTreeAccess.IsVisibleTo(CurrentUser, node)
                ? PartialView("_ProductAccessKeys", node)
                : NotFound();
        
        [HttpGet]
        [AuthorizeIsAdmin]
        public IActionResult NewServerAccessKey()
        {
            return GetPartialNewAccessKey(new EditAccessKeyViewModel()
            {
                CloseModal = true,
                Products = TreeValuesCache.GetProducts().ToList(),
                ReturnType = AccessKeyReturnType.Table,
                SelectedProductId = Guid.Empty
            });
        }

        [HttpGet]
        [ProductRoleFilterByEncodedProductId(nameof(selectedId), ProductRoleEnum.ProductManager)]
        public IActionResult NewAccessKey(string selectedId, bool closeModal = false, AccessKeyReturnType returnType = AccessKeyReturnType.Modal)
        {
            var key = new EditAccessKeyViewModel()
            {
                SelectedProductId = selectedId.ToGuid(),
                CloseModal = closeModal,
                ReturnType = returnType,
                Products = new List<ProductModel>(),
            };
            
            if (TreeValuesCache.TryGetProduct(selectedId, out var product))
                key.Products.Add(product);   

            return GetPartialNewAccessKey(key);
        }

        [HttpPost]
        [ProductRoleFilterByKey(nameof(key), ProductRoleEnum.ProductManager)]
        public IActionResult NewAccessKey(EditAccessKeyViewModel key)
        {
            // A key is issued for one product (#2213). "All products" is gone from the form, and a
            // new master key posted all the same is not made: it would be stored and listed as
            // active, and refused by the server in every request. The master keys made before
            // stay where they are: listed for admins with the unusable mark, and removable.
            if (key.IsMaster)
                ModelState.AddModelError(nameof(key.SelectedProductId), ProductNotSelected);

            if (!ModelState.IsValid)
            {
                if (key.ReturnType is not AccessKeyReturnType.Table)
                {
                    if (TreeValuesCache.TryGetProduct(key.SelectedProductId, out var product))
                        return GetPartialNewAccessKey(key.ToNotModify(product));
                    
                    return GetPartialNewAccessKey(key.ToNotModify([]));
                }

                return GetPartialNewAccessKey(key.ToNotModify(CurrentUser.IsAdmin ? TreeValuesCache.GetProducts().ToArray() : Array.Empty<ProductModel>()));
            }

            TreeValuesCache.AddAccessKey(key.ToModel(CurrentUser.Id));

            if (key.CloseModal)
                return Ok();
            
            if (key.ReturnType is AccessKeyReturnType.Modal)
                return GetPartialProductAccessKeys(key.SelectedProductId);

            return PartialView("_AllAccessKeys", GenerateFullViewModel());
        }

        [HttpGet]
        [ProductRoleFilterBySelectedKey(nameof(selectedKey), ProductRoleEnum.ProductManager)]
        public IActionResult ModifyAccessKey(string selectedKey, bool closeModal = false)
        {
            var key = TreeValuesCache.GetAccessKey(selectedKey.ToGuid());

            var editKey = new EditAccessKeyViewModel(key);
            if (key.IsMaster)
                editKey.ToMasterModify(closeModal);
            else if (TreeValuesCache.TryGetProduct(key.ProductId, out var product))
                editKey.ToModify(product, closeModal);

            return GetPartialNewAccessKey(editKey);
        }

        [HttpPost]
        // The form posts two ids, the key's and the product's. The role used to be checked on the posted
        // product id (ProductRoleFilterByKey) while the write goes by the key id, so a Manager of one
        // product who posted their own product id next to another key's id changed that key: a key of
        // another product or a master key. The role is judged here on the product the STORED key
        // belongs to, and the posted product id is replaced with it, so that the answer (the key list
        // of a product, or the dialog again) is built for the key's own product too.
        public IActionResult ModifyAccessKey(EditAccessKeyViewModel key)
        {
            var storedKey = TreeValuesCache.GetAccessKey(key.Id);
            if (storedKey is null)
                return NotFound();

            if (!CanManage(storedKey))
                return StatusCode(StatusCodes.Status403Forbidden);

            key.SelectedProductId = storedKey.ProductId;

            if (!ModelState.IsValid)
            {
                if (key.IsMaster)
                    key.ToMasterModify(key.CloseModal);
                else if (TreeValuesCache.TryGetProduct(key.SelectedProductId, out var product))
                    key.ToModify(product, key.CloseModal);
                
                return GetPartialNewAccessKey(key);
            }

            // The form has no "may send logs" box (#2037): that bit is an administrator's to
            // set through the management API, and the form keeps the key's own.
            var update = key.ToAccessKeyUpdate();

            if (storedKey.Permissions.HasFlag(KeyPermissions.CanSendLogs) && update.Permissions is { } permissions)
                update = update with { Permissions = permissions | KeyPermissions.CanSendLogs };

            TreeValuesCache.UpdateAccessKey(update);

            if (key.CloseModal)
                return Ok();

            return GetPartialProductAccessKeys(key.SelectedProductId);
        }

        [HttpPost]
        [ProductRoleFilterBySelectedKey(nameof(selectedKey), ProductRoleEnum.ProductManager)]
        public IActionResult RemoveAccessKeyFromAllTable(string selectedKey, bool fullTable)
        {
            var key = TreeValuesCache.RemoveAccessKey(selectedKey.ToGuid());

            if (fullTable)
                return AvailableAccessKeys();

            return PartialView("_AllAccessKeys", GenerateShortViewModel(key.ProductId));
        }

        [HttpPost]
        [ProductRoleFilterBySelectedKey(nameof(selectedKey), ProductRoleEnum.ProductManager)]
        public IActionResult BlockAccessKeyFromAllTable(string selectedKey, KeyState updatedState, bool fullTable)
        {
            var key = TreeValuesCache.GetAccessKey(selectedKey.ToGuid());
            if (updatedState == KeyState.Active && key.IsExpired)
                updatedState = KeyState.Expired;

            TreeValuesCache.UpdateAccessKeyState(selectedKey.ToGuid(), updatedState);

            if (fullTable)
                return AvailableAccessKeys();

            return PartialView("_AllAccessKeys", GenerateShortViewModel(key.ProductId));
        }

        // Who may change a stored key: an admin, or a Manager of the root product of the node the key
        // was issued for (roles are held per root product). A master key belongs to no product, and a
        // key whose product is gone has nobody to answer for it: both are the admins' alone.
        private bool CanManage(AccessKeyModel key) =>
            CurrentUser.IsAdmin ||
            (!key.IsMaster && TreeValuesCache.TryGetProduct(key.ProductId, out var product) && CurrentUser.IsManager(product.Root.Id));

        private PartialViewResult GetPartialProductAccessKeys(Guid productId)
        {
            _treeViewModel.Nodes.TryGetValue(productId, out var node);

            return PartialView("_ProductAccessKeys", node);
        }

        private PartialViewResult GetPartialNewAccessKey(EditAccessKeyViewModel key) =>
            PartialView("_NewAccessKey", key);

        private AccessKeyTableViewModel GenerateShortViewModel(Guid productId)
        {
            _treeViewModel.Nodes.TryGetValue(productId, out var productNode);
            return new()
            {
                Keys = productNode.GetAccessKeys()
            };
        }

        private AccessKeyTableViewModel GenerateFullViewModel(string searchKey = "")
        {
            return new()
            {
                Keys = GetAvailableAccessKeys().Where(x => (x.DisplayName ?? string.Empty).Contains(searchKey, StringComparison.OrdinalIgnoreCase) || x.Id.ToString().Contains(searchKey, StringComparison.OrdinalIgnoreCase)).ToList(),
                FullTable = true
            };
        }

        private List<AccessKeyViewModel> GetAvailableAccessKeys()
        {
            var keys = new List<AccessKeyViewModel>(1 << 5);

            var availableProducts = _treeViewModel.GetUserProducts(CurrentUser);
            foreach (var product in availableProducts)
            {
                if (_treeViewModel.Nodes.TryGetValue(product.Id, out var productViewModel))
                    keys.AddRange(productViewModel.GetAccessKeys());
            }

            keys = keys.OrderBy(key => key?.NodePath).ToList();
            var serverKeys = new List<AccessKeyViewModel>(1 << 4);

            if (CurrentUser.IsAdmin)
                serverKeys.AddRange(TreeValuesCache.GetMasterKeys().Select(x => new AccessKeyViewModel(x, null, x.AuthorId)));

            serverKeys.AddRange(keys);

            return serverKeys;
        }
    }
}