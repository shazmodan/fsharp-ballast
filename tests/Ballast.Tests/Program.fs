module Ballast.Tests.Program

open Expecto

[<EntryPoint>]
let main argv =
    runTestsWithCLIArgs [] argv (testList "Ballast" [ MetricsTests.tests; CompareTests.tests; ExtractionTests.tests; ProjectLoaderTests.tests; ScopeIndexTests.tests; SymbolExtractorTests.tests; ClassifierTests.tests; CSharpExtractorTests.tests; FactsTests.tests; CliTests.tests; FactsFileTests.tests; CompareCliTests.tests; HtmlReportTests.tests; NamesTests.tests; PublishTests.tests; AzureDevOpsTests.tests; FilterTests.tests; GitTests.tests; BatchTests.tests; CombinedTests.tests; BatchCliTests.tests ])
