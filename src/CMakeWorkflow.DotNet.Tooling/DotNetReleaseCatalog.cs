using System.Collections.Immutable;
using CMakeWorkflow.Tooling.Tools;

namespace CMakeWorkflow.DotNet.Tooling;

internal enum DotNetDistributionKind
{
    Sdk,
    Runtime,
    AspNetCoreRuntime,
    WindowsDesktopRuntime
}

internal sealed record DotNetCatalogDistribution(
    ManagedToolRelease Release,
    DotNetDistributionKind Kind,
    string PublishedSha512,
    long? MaximumExpandedBytes);

internal static class DotNetReleaseCatalog
{
    internal const string Revision = "dotnet-official-releases-2026-12-r1";
    internal const string SdkVersion = "10.0.405";
    internal const string RuntimeVersion = "10.0.16";

    internal static ImmutableArray<DotNetCatalogDistribution> Distributions { get; } =
    [
        new(
            new("dotnet-sdk", "10.0.405", "linux-x64",
                "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-linux-x64.tar.gz",
                "503f51433c556f1e9c7dacfd2f30d0c77fa4a4d0d9fb0d80859255a15f7fd56f",
                "4162851f7651ab5967b7d9c8f99f590ef195355d57b2b89dad0a0a038e03a986", null),
            DotNetDistributionKind.Sdk,
            "04194d97c08e371b9a91fa0617ad23dc6b228d3f7c776201c01af1433d569f95f3f30c88c6617c3bbc70f54eb8b4c4333a8b02bdb3ec80fb684dce54e2a37da5",
            null),
        new(
            new("dotnet-sdk", "10.0.405", "linux-arm64",
                "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-linux-arm64.tar.gz",
                "3b0d8c79e3d1344218bc998a5e6bef2024a6d033826d246911a23d810097af69",
                "d0e170f0d2fa520d4d5ed9fc1dbb7af4168f980a5dc2110835a9284e6de4c231", null),
            DotNetDistributionKind.Sdk,
            "edd11c67120c01ca567547f5eaf018fbff6dad7f3bf09b2528b81f4e52c99aec931be3a486552578b988937ef3fabf7a097e9d9fdc91473c79503ae3cee8d7bb",
            null),
        new(
            new("dotnet-sdk", "10.0.405", "osx-arm64",
                "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-osx-arm64.tar.gz",
                "e9a9245d260d7d1b988906d5758749454d2b1448fd3cabee219cf753eedcec32",
                "b29abb9ec1a7372e9961e294cf8cde3feb312abbc44a723f402090c5d25d1ca7", null),
            DotNetDistributionKind.Sdk,
            "4930fde3d05c805ea811953d18fdad639dc5b06d865a24a5cbfa19552ec136b5cd30795d73c9cac5df4ec7e3f8c9236df154d2edb3ee3adbee0156f674cf4543",
            null),
        new(
            new("dotnet-sdk", "10.0.405", "osx-x64",
                "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-osx-x64.tar.gz",
                "760e29533f567fcf68635b7dcfb3518d268e2e1465986a50ce0a8f0a05a68610",
                "991ef22f1174419abd1b481282cf02f1e1d0754028dccba7c204bd96bdcaf993", null),
            DotNetDistributionKind.Sdk,
            "7bfabbb3225bf94932bbc22e2bd736b4198c4411845de25e0f20c890acc018d3748932e243110a378d328e4fef46869e484d74078b180fbf596f5ded22db77e5",
            null),
        new(
            new("dotnet-sdk", "10.0.405", "win-arm64",
                "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-arm64.zip",
                "bd6299210afa1a9147ae8c06b4f26e0abde0b86f9dda5810aecab24a7f6ac990",
                "69ea7da2cbb316435679f72b4f3a5eac91ed5576d83206de6d76436586c3329b", null),
            DotNetDistributionKind.Sdk,
            "a96be4113967276934d3824b673339ed64eb1ec5420b101540453b7d47a235597885541de1cd0aba92d6b7ddb287d98681dbc9fa017cf431a66ec7dd20e6b8be",
            1024L * 1024 * 1024),
        new(
            new("dotnet-sdk", "10.0.405", "win-x64",
                "https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.zip",
                "d88229e853e254122027af63a802d62bbc70e3e83779b1a7adfebb00def9c794",
                "6349b2792813873d9e9249adb8956317627e106cc1aad071fd59ac84cb499e9e", null),
            DotNetDistributionKind.Sdk,
            "0f6f74b00a3a610520f722ae54ef00fdd5039df797eae23f42ed705a0d7d156759ca4aedbf888f5039d60d75e9a547e330e03e3f73a567a06c519fb09237c282",
            1024L * 1024 * 1024),
        new(
            new("dotnet-runtime", "10.0.16", "linux-arm64",
                "https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.16/dotnet-runtime-10.0.16-linux-arm64.tar.gz",
                "219cce608c7d8d1c80190c6417a7ebb92cd8889fab6c709bab765707fc8c580a",
                "7e49c6710c886ab2c4c2dbcd8d838638d844ef92ef6f92e8711f8db7cc6e644a", null),
            DotNetDistributionKind.Runtime,
            "b49e0acb2ec8c0c0d47b10d7aaef4d400f3bf621823bf3522e589fa3ffe2afd2728a1b8405ef5bc2df6ff5d04ec77389878bc0c0e351d2fe07bfac6e1b8895c7",
            null),
        new(
            new("dotnet-runtime", "10.0.16", "linux-x64",
                "https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.16/dotnet-runtime-10.0.16-linux-x64.tar.gz",
                "44eba45968ab7c657bb4eed34de8833c0e682703ab86d0748bb837f0e349f123",
                "a86d60e2b87fdb98940bcc1e6374bc074a65d0a889880745238dad36e682e216", null),
            DotNetDistributionKind.Runtime,
            "b4cd850a1a2e35254220372ee825feca202df3f51d869c14e7b98ea348ee125c3bbc4f6fa41270f73041d3a167cac2010f148aa2e3070c7791eeb75ad706265d",
            null),
        new(
            new("dotnet-runtime", "10.0.16", "osx-arm64",
                "https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.16/dotnet-runtime-10.0.16-osx-arm64.tar.gz",
                "fa832935df78a4fc7888645bc7adf7fa6ec402acb94b3b032e32d74904409b52",
                "6bba20062ab29cb2da1506fe0dbb16d4e981710a67e695ad96166bd21043f58f", null),
            DotNetDistributionKind.Runtime,
            "33373e33c543962c02936761c1f5f0fa766896b503f878bc4b6bcb153175f1595e2788c40a9c8592bfc338cfc13080189668cc9b97dba396d8370dee1ba727f7",
            null),
        new(
            new("dotnet-runtime", "10.0.16", "osx-x64",
                "https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.16/dotnet-runtime-10.0.16-osx-x64.tar.gz",
                "d8ff8ec4cf6d5b55f30a144e24b6127a0fcf14ba1a0f88eeee29a6c1fe1288d2",
                "94da17b93b9856c8d848d87cc090c85359dcfaeb91585c8cb0dd8d6091071243", null),
            DotNetDistributionKind.Runtime,
            "d0ee2807121728e01e0520f8e87c6cec3f0b450c86e6ceb41e52b73df2a02cf5f13d9845f7c2df0085ae93346710c4de12c91ddafe079d336f5ce78b9a2fa5cb",
            null),
        new(
            new("dotnet-runtime", "10.0.16", "win-arm64",
                "https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.16/dotnet-runtime-10.0.16-win-arm64.zip",
                "ffb9ec249a03cbbc6dcd3218b1815c597c19a279ee18211a27e6cf99d199b3e1",
                "e41886a9ef9c85c93923a1d5299fa08a17b7738c968aecd2f4d1d01ed76010ae", null),
            DotNetDistributionKind.Runtime,
            "e72917884cf40bc236d201797916dda0d0f40a1f753163affaecd9b022f115f27bf37fa1e2d44a294370ff27c4233c1c8ef669c5ccf1ef781ef5b498cbf04caf",
            null),
        new(
            new("dotnet-runtime", "10.0.16", "win-x64",
                "https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.16/dotnet-runtime-10.0.16-win-x64.zip",
                "d1259eddbd6dcbceee3ec848373bbd22dffc49961807fea1912e2da29ce61e74",
                "ef10349dc580d29d90626346e7a206feb38662846f3eea01ac6e68212ecd9756", null),
            DotNetDistributionKind.Runtime,
            "49d59abed15d08c1369a9b8b4441dc472ef95a915d38c0c1090d0b2d6b5fa9e430cf4e6a410629afeab54dac4b3b0d102ebcdc07ae3930f5954dcf8fe0c30858",
            null),
        new(
            new("dotnet-aspnetcore-runtime", "10.0.16", "linux-arm64",
                "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/10.0.16/aspnetcore-runtime-10.0.16-linux-arm64.tar.gz",
                "b858b1e2d93e998f25f8e768a46a1ee45b984f5ccd7f95ec101f49daa193d89c",
                "ccc4d0107b4cc2e1b23fe614226a52d0742d05472018f86eac4a67cce57aa5ce", null),
            DotNetDistributionKind.AspNetCoreRuntime,
            "8f7b6d3350e9c7387fa55dc8deb19c8a797462714d38343f016ef6c388cc78c38bc9fc5dfa5e317f2098dcd968a43dd1792dfdcdf25d29bd1587e6b1fbd3d0f6",
            null),
        new(
            new("dotnet-aspnetcore-runtime", "10.0.16", "linux-x64",
                "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/10.0.16/aspnetcore-runtime-10.0.16-linux-x64.tar.gz",
                "bb225aa1cf980003c5f6127cfd3311095464a02d387d3f6fea40660cc83577fb",
                "e3a6e97855983f824a74814b2dc4fb49c194caffe9664cb496d3ef2805ff1a70", null),
            DotNetDistributionKind.AspNetCoreRuntime,
            "83b3fb5c730d118e3dfc23b3ec3bc52b3340bf793a73ed16c1e4d15fc8baf85ebe4b4d52f5ca2dc542dda67a55c060bc8911204ba2f3217d4b644b966cf1aa72",
            null),
        new(
            new("dotnet-aspnetcore-runtime", "10.0.16", "osx-arm64",
                "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/10.0.16/aspnetcore-runtime-10.0.16-osx-arm64.tar.gz",
                "e0cf9c7d49596b821a339293760a69e200c996bd09a172d4f1d26f0d16f1ed33",
                "41cd6864764c88eac112f0115a77d97368b4c7e8b0eb7379fd625232665bff9d", null),
            DotNetDistributionKind.AspNetCoreRuntime,
            "4e41877a87158cb2867de438227471a1afcdcb3e7ec042d89d458b5e0b35191f694346be7ff85dcac31cbd0dc6467aba2381c18b86f9b87e99c956db40ef84ea",
            null),
        new(
            new("dotnet-aspnetcore-runtime", "10.0.16", "osx-x64",
                "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/10.0.16/aspnetcore-runtime-10.0.16-osx-x64.tar.gz",
                "1a64836a3b69b966abe2892bd22c2a99718c48426bea29a8891a8a529c795fe9",
                "947558acd429f66bc5c075836a91b2d3dfe4afb85b59153e292d3d73d3553e43", null),
            DotNetDistributionKind.AspNetCoreRuntime,
            "7eef701dbcc5af6093e58375dbd369050c5e53e3e3ab4a6c8fac609d1d8bb8cf8ec9c525074dafb58fc7d0d0829bbddf40a644e96b16b73a4202b2cc80afbbba",
            null),
        new(
            new("dotnet-aspnetcore-runtime", "10.0.16", "win-arm64",
                "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/10.0.16/aspnetcore-runtime-10.0.16-win-arm64.zip",
                "17af645e851cd2f894a9735c407db742362e3824d569e2aadd4ec9f994d2e9fb",
                "5e153f336331b15ed14212f3ad08ae42a48c021323e828b89419fffe9ba2c784", null),
            DotNetDistributionKind.AspNetCoreRuntime,
            "fab895e6b7eec9fd0c09aa3def1d0f39178648257b9641026a4963249229309fb0681c0016a3bf8514f156dc492dfa39774ec49eb3295c19b9246ea9445400c9",
            null),
        new(
            new("dotnet-aspnetcore-runtime", "10.0.16", "win-x64",
                "https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/10.0.16/aspnetcore-runtime-10.0.16-win-x64.zip",
                "860dbfb87414ca8950ada0b482ece4483fe383bf1ff9e34ddf1194bb72ca2e54",
                "d52b8bad94c3acc001b9ea465dae6444320c5ae6368466b09789a5d580842fa9", null),
            DotNetDistributionKind.AspNetCoreRuntime,
            "f269067d5c062825b6fde8a098fe04454827dc33f61a553214526b436199d717dd800e601e4c357deb49662614ce30a1cc7e809b6d12ee0e6c8bacf94beb6c8f",
            null),
        new(
            new("dotnet-windowsdesktop", "10.0.16", "win-arm64",
                "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-arm64.zip",
                "f4fd3fa0b66563035555d00a576cc9c663b4cc77b7f39651026b1385fc0b5561",
                "d5841ae8f682a887e88f430c94502f308413d2463d18678fd78509844718d504", null),
            DotNetDistributionKind.WindowsDesktopRuntime,
            "c0981b394dc9390499932ec693f663fa0862455f6d0c0ef4674e1d2343a5ba0910cd51a69cceb49777b30aad31ff841b79f25e8cf51643cc100ad6ad12dad67e",
            null),
        new(
            new("dotnet-windowsdesktop", "10.0.16", "win-x64",
                "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.zip",
                "a9cd791a6f2439f13042effa8ac18904910510ac923d30771b5fed16d58c3df2",
                "d83860191d7f81e32cd0c49cb30660fbe2ce6f7dfe09ae8fc3ec5cb95dc438c0", null),
            DotNetDistributionKind.WindowsDesktopRuntime,
            "081637c3a6da892d79d44b7590bbfb5d773788999b91b56dc3a944bc292f5c52a158861b3d71f685037702604aec89e48b2d938407d44b582eb80513de361a76",
            null),
    ];

    internal static ManagedToolRelease? FindSdk(string rid, string? version = null) =>
        Distributions.FirstOrDefault(item => item.Kind == DotNetDistributionKind.Sdk && item.Release.Platform == rid &&
                                             (version is null || item.Release.Version == version))?.Release;

    internal static DotNetCatalogDistribution? Find(DotNetDistributionKind kind, string rid, string? version = null) =>
        Distributions.FirstOrDefault(item => item.Kind == kind && item.Release.Platform == rid &&
                                             (version is null || item.Release.Version == version));
}