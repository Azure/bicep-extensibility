# Bicep extensibility

[![codecov](https://codecov.io/gh/Azure/bicep-extensibility/branch/main/graph/badge.svg)](https://codecov.io/gh/Azure/bicep-extensibility)

The repository contains source code for Bicep extensibility core package and first party providers owned by the Bicep team, including:
- [Azure.Deployments.Extensibility.Core](src/Azure.Deployments.Extensibility.Core/)
- [Azure.Deployments.Extensibility.Providers.Kubernetes](src/Azure.Deployments.Extensibility.Providers.Kubernetes/)

## Tests and CI

Build the root solution in `Release` before running tests with `--no-build`.
The TypeGeneration test helpers belong to the solution so they use the same
configuration as the test assembly, including in a clean checkout.

The [CI workflow](.github/workflows/ci.yml) runs existing component tests on Linux
and TypeGeneration tests on Windows. The Linux lane excludes TypeGeneration tests;
the Windows lane runs their complete test project, including integration tests.
Unix validation for TypeGeneration is out of scope.

```powershell
dotnet build Azure.Deployments.Extensibility.sln --configuration Release
dotnet test src\Azure.Deployments.Extensibility.TypeGeneration.Tests\Azure.Deployments.Extensibility.TypeGeneration.Tests.csproj --configuration Release --no-build --collect:"XPlat Code Coverage" --logger trx --results-directory TestResults
```

Both lanes retain test results and upload coverage to the same commit in Codecov,
with separate flags. A failed upload fails its CI job; coverage thresholds are not
lowered. The Windows job tests the command-line Build path, not Visual Studio UI.

## Contributing

This project welcomes contributions and suggestions.  Most contributions require you to agree to a
Contributor License Agreement (CLA) declaring that you have the right to, and actually do, grant us
the rights to use your contribution. For details, visit https://cla.opensource.microsoft.com.

When you submit a pull request, a CLA bot will automatically determine whether you need to provide
a CLA and decorate the PR appropriately (e.g., status check, comment). Simply follow the instructions
provided by the bot. You will only need to do this once across all repos using our CLA.

This project has adopted the [Microsoft Open Source Code of Conduct](https://opensource.microsoft.com/codeofconduct/).
For more information see the [Code of Conduct FAQ](https://opensource.microsoft.com/codeofconduct/faq/) or
contact [opencode@microsoft.com](mailto:opencode@microsoft.com) with any additional questions or comments.

## Trademarks

This project may contain trademarks or logos for projects, products, or services. Authorized use of Microsoft 
trademarks or logos is subject to and must follow 
[Microsoft's Trademark & Brand Guidelines](https://www.microsoft.com/en-us/legal/intellectualproperty/trademarks/usage/general).
Use of Microsoft trademarks or logos in modified versions of this project must not cause confusion or imply Microsoft sponsorship.
Any use of third-party trademarks or logos are subject to those third-party's policies.