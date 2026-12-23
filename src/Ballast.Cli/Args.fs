module Ballast.Cli.Args

open Argu

type ReportFormat =
    | Table
    | Json
    | Csv
    | Html
    | Sarif

type LevelOption =
    | Project
    | Namespace
    | Module

type ProfileOption =
    | Functional
    | Classic

[<RequireQualifiedAccess>]
type ZoneOption =
    | Pain
    | Uselessness

[<RequireQualifiedAccess>]
type PublishMethodOption =
    | Put
    | Post

type Arguments =
    | [<MainCommand; Unique>] Path of path: string
    | Level of level: LevelOption
    | Profile of profile: ProfileOption
    | Format of format: ReportFormat
    | Output of file: string
    | Include_Tests
    | Include_External
    | Exclude of glob: string
    | Configuration of name: string
    | Framework of tfm: string
    | No_Restore
    | Distance_Threshold of threshold: float
    | Max_Distance of distance: float
    | Effect_Threshold of threshold: float
    | Fail_On_Zone of zone: ZoneOption
    | Min_Score of score: int
    | No_Recommendations
    | [<CustomCommandLine("--facts")>] Write_Facts of file: string
    | [<CustomCommandLine("--compare")>] Compare_With of file: string
    | Fail_On_Warning
    | Ado_Url of url: string
    | [<CustomCommandLine("--filter")>] Repo_Filter of file: string
    | Publish_Url of template: string
    | Publish_Method of method: PublishMethodOption
    | Token_Env of name: string
    | Publish_Token_Env of name: string
    | Work_Dir of dir: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Path _ -> "the .fsproj, .csproj, .sln or .slnx file to analyse."
            | Level _ -> "what counts as a component: project, namespace or module (default: namespace)."
            | Profile _ -> "what counts as abstract: functional or classic (default: functional)."
            | Format _ -> "report format: table, json, csv or html (default: table). With --compare: table, json or sarif."
            | Output _ -> "write the report to this file instead of the console; with --ado-url, the run's combined JSON document."
            | Include_Tests -> "include test projects, which are left out by default."
            | Include_External -> "count dependencies on NuGet packages as coupling."
            | Exclude _ -> "leave components whose name matches this glob out of the report. Repeatable."
            | Configuration _ -> "build configuration to analyse (default: Debug)."
            | Framework _ -> "target framework to analyse (default: the project's first)."
            | No_Restore -> "do not run dotnet restore first."
            | Distance_Threshold _ -> "distance beyond which a component is given a zone, 0 to 1 (default: 0.5)."
            | Max_Distance _ -> "exit with code 1 if any component's distance exceeds this, 0 to 1."
            | Effect_Threshold _ ->
                "under the functional profile, effectfulness beyond which a stable concrete component is in the Zone of Pain, 0 to 1 (default: 0.25)."
            | Fail_On_Zone _ -> "exit with code 1 if any component is in this zone: pain or uselessness. Repeatable."
            | Min_Score _ -> "exit with code 1 if the balance score is below this, 0 to 100."
            | No_Recommendations -> "leave the recommendations out of the report: the section in table and html, the advice column in csv and the recommendations object in json."
            | Write_Facts _ ->
                "instead of a report, write the declarations, effects and dependencies to this file, for a later --compare."
            | Compare_With _ ->
                "instead of a report, show what got worse since this file, which --facts wrote for the code before the change."
            | Fail_On_Warning -> "with --compare, exit with code 1 if there is a warning."
            | Ado_Url _ ->
                "Azure DevOps mode: analyse every solution in the repositories under this collection or project URL instead of a path."
            | Repo_Filter _ ->
                "with --ado-url, analyse only the repositories this JSON filter names (default: ./repos.json when it exists)."
            | Publish_Url _ ->
                "with --ado-url, send the run's combined JSON document to this http(s) URL."
            | Publish_Method _ -> "with --publish-url, the HTTP method: put or post (default: put)."
            | Token_Env _ -> "with --ado-url, the environment variable that holds the personal access token (default: BALLAST_PAT)."
            | Publish_Token_Env _ -> "with --publish-url, the environment variable that holds the token for the URL (default: the clone token)."
            | Work_Dir _ -> "with --ado-url, clone into this folder and keep the clones (default: a temporary folder, deleted afterwards)."
