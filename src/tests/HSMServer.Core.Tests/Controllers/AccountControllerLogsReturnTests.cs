using HSMServer.Authentication;
using HSMServer.Controllers;
using HSMServer.Model.Authentication;
using HSMServer.Model.ViewModel;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace HSMServer.Core.Tests.Controllers
{
    // A reader who is not signed in on the address of an "Open logs" link signs in and lands in the log store's web UI, with
    // the query vmui keeps after '#' (#2034). Only a local address under /logs/ is followed; everything else goes to /Home.
    public sealed class AccountControllerLogsReturnTests
    {
        private const string Vmui = "/logs/short/select/vmui/";
        private const string Hash = "#/?query=%7Bproduct%20in%20%28%22Shop%22%29%7D&g0.range_input=1h&accountID=0&projectID=0";

        private static readonly IUrlHelper Url = new UrlHelper(new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor()));


        [Theory]
        [InlineData(Vmui)]
        [InlineData(Vmui + Hash)]
        [InlineData("/logs/long/select/vmui/?x=1")]
        public void TheLogStoresWebUi_IsFollowed(string returnUrl)
        {
            Assert.Equal(returnUrl, LogsSignInReturn.Target(returnUrl, Url.IsLocalUrl));
        }

        // A product with many log names: its link's query is long, and the return still holds it.
        [Fact]
        public void ALongQuery_IsFollowed()
        {
            var names = string.Join("%2C", System.Linq.Enumerable.Range(1, 400).Select(i => $"%22{new string('a', 197)}{i:D3}%22"));
            var returnUrl = $"{Vmui}#/?query=%7Bproduct%20in%20%28{names}%29%7D&g0.range_input=1h";

            Assert.True(returnUrl.Length > 80_000);
            Assert.Equal(returnUrl, LogsSignInReturn.Target(returnUrl, Url.IsLocalUrl));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("/Home")]
        [InlineData("/Home/GetPartial")]
        [InlineData("/logs")]
        [InlineData("/Logs/short/select/vmui/")]
        [InlineData("//evil.example/logs/")]
        [InlineData("/\\evil.example/logs/")]
        [InlineData("https://evil.example/logs/short/")]
        [InlineData("http://evil.example/logs/")]
        [InlineData("/logs/../Home")]
        [InlineData("/logs/short/../../Home")]
        [InlineData("/logs/%2e%2e/Home")]
        [InlineData("/logs/%2E%2E%2FHome")]
        [InlineData("/logs/..%2fHome")]
        [InlineData("/logs/%252e%252e/Home")]
        [InlineData("/logs/%2F%2Fevil.example")]
        [InlineData("/logs//evil.example")]
        [InlineData("/logs/%5Cevil.example")]
        [InlineData("/logs/\\evil.example")]
        [InlineData("%2Flogs%2Fshort%2F")]
        [InlineData("%2F%2Fevil.example%2Flogs%2F")]
        [InlineData("/%2F/evil.example/logs/")]
        [InlineData("/logs/short/\r\nSet-Cookie: x=1")]
        [InlineData("/logs/short/ x")]
        [InlineData("/logs/short/select/vmui/#/?query=caf\u00e9")]
        public void AnyOtherAddress_IsNotFollowed(string returnUrl)
        {
            Assert.Null(LogsSignInReturn.Target(returnUrl, Url.IsLocalUrl));
        }

        [Fact]
        public async Task TheRightPassword_LandsInTheLogStoresWebUi_WithItsQuery()
        {
            var controller = Controller(out _);

            var answer = await controller.Authenticate(new LoginViewModel { Username = "reader", Password = "right", ReturnUrl = Vmui + Hash });

            Assert.Equal(Vmui + Hash, Assert.IsType<RedirectResult>(answer).Url);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("/Home/GetPartial")]
        [InlineData("//evil.example/logs/")]
        [InlineData("/logs/../Home")]
        public async Task AnyOtherReturn_LandsOnHome_AsBefore(string returnUrl)
        {
            var answer = await Controller(out _).Authenticate(new LoginViewModel { Username = "reader", Password = "right", ReturnUrl = returnUrl });

            Assert.Equal("/Home", Assert.IsType<RedirectResult>(answer).Url);
        }

        // A wrong password first: the sign-in page again, with the return and its query; then the right one lands there.
        [Fact]
        public async Task AWrongPasswordFirst_KeepsTheReturnAndItsQuery_ForTheNextAttempt()
        {
            var controller = Controller(out var signIn);

            var failed = Assert.IsType<RedirectResult>(await controller.Authenticate(new LoginViewModel { Username = "reader", Password = "wrong", ReturnUrl = Vmui + Hash }));

            Assert.Equal("/Account/Index?ReturnUrl=" + Uri.EscapeDataString(Vmui) + Hash, failed.Url);
            signIn.Verify(s => s.SignInAsync(It.IsAny<HttpContext>(), It.IsAny<string>(), It.IsAny<System.Security.Claims.ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()), Times.Never);

            // The page as the browser opens it: the query's ReturnUrl in the form, the hash added by the page's script.
            var page = Assert.IsType<ViewResult>(controller.Index(returnUrl: Vmui));
            var form = Assert.IsType<LoginViewModel>(page.Model);
            Assert.Equal(Vmui, form.ReturnUrl);

            var answer = await controller.Authenticate(new LoginViewModel { Username = "reader", Password = "right", ReturnUrl = form.ReturnUrl + Hash });

            Assert.Equal(Vmui + Hash, Assert.IsType<RedirectResult>(answer).Url);
        }

        // Without script the page posts the return without the hash: the reader lands in vmui, only without the filter.
        [Fact]
        public async Task WithoutScript_TheReaderStillLandsInTheWebUi()
        {
            var answer = await Controller(out _).Authenticate(new LoginViewModel { Username = "reader", Password = "right", ReturnUrl = Vmui });

            Assert.Equal(Vmui, Assert.IsType<RedirectResult>(answer).Url);
        }

        [Theory]
        [InlineData("/Home/GetPartial")]
        [InlineData("//evil.example/logs/")]
        public void TheSignInPage_KeepsNoOtherReturn(string returnUrl)
        {
            Assert.Null(Assert.IsType<LoginViewModel>(Assert.IsType<ViewResult>(Controller(out _).Index(returnUrl: returnUrl)).Model).ReturnUrl);
        }


        private static AccountController Controller(out Mock<IAuthenticationService> signIn)
        {
            var services = new ServiceCollection();
            var users = new Mock<IUserManager>();

            signIn = new Mock<IAuthenticationService>();
            users.Setup(u => u.TryAuthenticate("reader", "right")).Returns(true);

            services.AddSingleton(signIn.Object);
            services.AddLogging();
            services.AddControllersWithViews();

            var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
            var context = new ActionContext(http, new RouteData(), new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor());

            return new AccountController(users.Object, null, new OidcConfig(), NullLogger<AccountController>.Instance)
            {
                ControllerContext = new ControllerContext(context),
                Url = new UrlHelper(context),
                TempData = new TempDataDictionary(http, Mock.Of<ITempDataProvider>()),
            };
        }
    }
}
