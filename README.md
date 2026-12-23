# fsharp-ballast

[![NuGet](https://img.shields.io/nuget/v/fsharp-ballast)](https://www.nuget.org/packages/fsharp-ballast)
[![CI](https://github.com/shazmodan/fsharp-ballast/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/shazmodan/fsharp-ballast/actions/workflows/ci.yml)
[![Buy Me a Coffee](https://img.shields.io/badge/Buy%20Me%20a%20Coffee-support-FFDD00?logo=buymeacoffee&logoColor=black)](https://buymeacoffee.com/shazmodan)

A command-line tool that measures Robert C. Martin's package metrics for F# and C# code: **Abstractness**, **Instability** and **Distance from the Main Sequence**, plus **effectfulness**. Point it at a project or solution and it reports how each component balances stability against abstraction, and which ones sit in the Zone of Pain or the Zone of Uselessness.

It reads F# through the F# compiler and C# through Roslyn, so it sees the declarations you wrote rather than the extra types the compilers generate. A solution can mix both languages.

## Why the name "ballast"?
Ballast primarily means a heavy material or device used to provide stability, balance, or a steady foundation.
Also in Swedish it means "the coolest" 😎

## Install

Install it as a global tool from NuGet:

```
dotnet tool install --global fsharp-ballast
```

Or as a local tool in a repository:

```
dotnet new tool-manifest
dotnet tool install fsharp-ballast
dotnet fsharp-ballast MySolution.sln
```

The version is below 1.0, so options and report formats may still change between releases.

It needs the .NET SDK your projects build with, because it evaluates them with MSBuild. It restores them first, but never builds them.

## Usage

```
fsharp-ballast MySolution.slnx
fsharp-ballast src/MyApp/MyApp.fsproj --format html --output metrics.html
fsharp-ballast MySolution.sln --level project --max-distance 0.7
```

```
Component                   Nc  Na  Ca  Ce      A      I      D      E   Data  Zone
EffectZones::Fixture.Pure    2   0   1   0  0.000  0.000  1.000  0.000  0.500
EffectZones::Fixture.Store   2   0   1   0  0.000  0.000  1.000  1.000  0.000  pain
EffectZones::Fixture.App     1   0   0   1  0.000  1.000  0.000  1.000  0.000

3 components, mean distance 0.667, 0 isolated, balance score 60/100
```

`Pure` and `Store` are both stable and concrete, but only `Store` has side effects, so only `Store` is in the Zone of Pain.

After the summary, the table lists recommendations: general guidance on moving toward the main sequence, then advice for each component beyond the distance threshold, furthest first. The HTML report has the same section. CSV ends each row with an `advice` column, empty for components that need none, and JSON ends with a `recommendations` object holding the guidance and the advice for each component. Pass `--no-recommendations` to leave all of it out.

## Options

| Option | Effect |
| --- | --- |
| `--level project\|namespace\|module` | What counts as a component. Default: `namespace` |
| `--profile functional\|classic` | What counts as abstract. Default: `functional` |
| `--format table\|json\|csv\|html` | Report format. Default: `table`. With `--compare`: `table`, `json` or `sarif` |
| `--output <file>` | Write the report to a file instead of the console |
| `--include-tests` | Include test projects, which are left out by default |
| `--include-external` | Count dependencies on NuGet packages as coupling |
| `--exclude <glob>` | Leave matching components out of the report. Repeatable |
| `--configuration <name>` | Build configuration to analyse. Default: `Debug` |
| `--framework <tfm>` | Target framework to analyse. Default: the project's first |
| `--no-restore` | Do not run `dotnet restore` first |
| `--distance-threshold <0..1>` | Distance beyond which a component gets a zone. Default: `0.5` |
| `--max-distance <0..1>` | Exit with code 1 if any component's distance exceeds this |
| `--effect-threshold <0..1>` | Under the `functional` profile, effectfulness beyond which a stable concrete component is in the Zone of Pain. Default: `0.25` |
| `--fail-on-zone pain\|uselessness` | Exit with code 1 if any component is in this zone. Repeatable |
| `--min-score <0..100>` | Exit with code 1 if the [balance score](#balance-score) is below this. A report with no score, because no component has a defined distance, passes |
| `--no-recommendations` | Leave the recommendations out of the report: the section in `table` and `html`, the `advice` column in `csv` and the `recommendations` object in `json` |
| `--facts <file>` | Write what a later `--compare` needs to this file, instead of a report |
| `--compare <file>` | Show what got worse since the facts in this file, instead of a report. See [Comparing a change with its base](#comparing-a-change-with-its-base) |
| `--fail-on-warning` | With `--compare`, exit with code 1 if there is a warning |

Test projects are recognised by the MSBuild `IsTestProject` property, which `Microsoft.NET.Test.Sdk` sets. A test project without it is analysed unless you exclude it. `--exclude` only hides components from the report: their dependencies still count in other components' numbers.

The HTML report is a single self-contained page with a plot of every component against the main sequence, recommendations for each component beyond the distance threshold, and the full table. It works offline and in light or dark mode.

## Comparing a change with its base

The metrics describe a whole code base. To see what one change made worse, also in code that was not good before, write the facts of the code before the change and compare with them:

```
git worktree add ../base main
fsharp-ballast ../base/MySolution.slnx --facts base.json
fsharp-ballast MySolution.slnx --compare base.json
```

```
src/Store/Files.fs(14): warning BAL001: Shop.Store.Files.save uses System.IO.File, and 2 other components depend on its component. Move the side effect to the code that calls it, at the edge of the program, and pass the result in as a value.

1 warning, 0 notes
```

| Rule | Reports |
| --- | --- |
| BAL001 | A new side effect in a component that others depend on: a warning for an [effectful API](#what-counts-as-effectful) or mutable state, a note for a sign of one, such as a function that returns `unit` |
| BAL002 | A new dependency on code with side effects in another component, from a component that others depend on. It is reported at the caller |
| BAL003 | A new abstraction that nothing uses. Always a note |
| BAL004 | Code that is not analysed because it says that it is generated, is in an `obj` folder or calls itself a test project. A warning, except for a new test project that no analysed code depends on, which is a note |

- What was there before is never reported, however bad it is. Neither is code that only moved to another line, or that was renamed with the same content.
- Code in a component that nothing depends on is the edge of the program, where side effects belong, so BAL001 and BAL002 leave it alone.
- The comparison does not use the metrics, so adding an interface or a few pure types does not make a finding go away.
- Both runs need the same `--level`, `--include-tests`, `--configuration` and `--framework`. `--exclude` leaves out the findings of a component.
- The exit code is 0 with findings too, unless you give `--fail-on-warning`. Files are relative to the folder of the analysed solution or project.

[ADR 0003](https://github.com/shazmodan/fsharp-ballast/blob/main/docs/adr/0003-compare-with-base.md) has the reasons.

## Building from source

To try the latest code, or a change of your own, before it is released, clone the repository, pack the tool and install it from the local package. Building needs the .NET 10 SDK.

```
git clone https://github.com/shazmodan/fsharp-ballast.git
cd fsharp-ballast
dotnet pack src/Ballast.Cli -c Release -o ./nupkg
dotnet tool install --global fsharp-ballast --add-source ./nupkg
```

If the tool is already installed, from NuGet or from an earlier pack, `install` refuses. Run `dotnet tool update --global fsharp-ballast --add-source ./nupkg` instead.

NuGet caches a package by its version, so a new pack with the same version can be ignored in favour of the cached one. Raise `<Version>` in `src/Ballast.Cli/Ballast.Cli.fsproj` before packing, for example to `0.1.1-local`. Or uninstall the tool and clear the cache, which makes every project download its packages again on the next restore:

```
dotnet tool uninstall --global fsharp-ballast
dotnet nuget locals global-packages --clear
```

To run it from the clone without installing it:

```
dotnet run --project src/Ballast.Cli -- path/to/MySolution.slnx --format html --output report.html
```

To remove it, run `dotnet tool uninstall --global fsharp-ballast`.

## The metrics

The metrics come from Robert C. Martin's work on package design, in *Agile Software Development: Principles, Patterns, and Practices*. They measure each component, which is a namespace by default, or a project or module with `--level`. Together they show whether a component is easy to change where it needs to be and safe to depend on where it needs to be.

### Instability

Instability, I, measures how hard a component is to change, judged by its dependencies:

```
I = Ce / (Ca + Ce)
```

- **Afferent coupling**, Ca, counts the declarations outside the component that depend on it. These are its incoming dependencies, the code that may break when it changes.
- **Efferent coupling**, Ce, counts the declarations inside the component that depend on something outside it. These are its outgoing dependencies, the reasons it may have to change.

I runs from 0 to 1. A component at 0 is **stable**: others depend on it and it depends on nothing, so a change to it ripples out to all its dependents. That makes it hard to change, but it also has no reason to change because of others. A component at 1 is **unstable**: nothing depends on it and it depends on others, so it is free to change, and changes elsewhere may force it to.

Neither end is bad. Martin's Stable Dependencies Principle says dependencies should point toward stability: a component should only depend on components more stable than itself.

### Abstractness

Abstractness, A, measures how much of a component is contract rather than implementation:

```
A = Na / Nc
```

Nc counts the component's declarations: types, and modules that contain values or functions. Na counts the abstract ones among them. A runs from 0, fully concrete, to 1, fully abstract.

Classic object-oriented tools count interfaces and abstract classes as abstract. In functional code a contract is usually a function type, so under the default `functional` profile delegates, function-type abbreviations, records of functions and free-monad instruction unions count too. [What counts as abstract](#what-counts-as-abstract) has examples.

Martin's Stable Abstractions Principle says a component should be as abstract as it is stable. A stable component should be abstract, so it can be extended without being changed. An unstable component should be concrete, because its implementation is what is meant to change.

### Distance from the Main Sequence

Plot every component with I on the x axis and A on the y axis. The two principles together say components should lie on the line from (0, 1), stable and abstract, to (1, 0), unstable and concrete. Martin calls this line the **main sequence**. A component on it has the balance between abstractness and stability that its dependencies call for.

The distance from the main sequence, D, measures how far a component is from that balance:

```
D = |A + I - 1|
```

D runs from 0, on the line, to 1, in one of the two corners furthest from it. A low mean distance across a code base means its components are generally balanced. A high D on one component points to a design worth looking at, and which side of the line it is on says what kind of problem it is.

### Balance score

The balance score sums the distances up as one number from 0 to 100, where 100 means every component is on the main sequence. It is shown after the summary, as `balanceScore` in JSON, and in the HTML report's subtitle.

```
score = round(100 × (1 − Σ(Nc × penalty) / ΣNc))
```

- A component's **penalty** is its distance D, with one exception. Under the `functional` profile, a component below the main sequence (A + I < 1), on the side of [the Zone of Pain](#the-zone-of-pain), is too concrete for its stability, and that is only a problem if it has side effects. So its D is scaled by `E / --effect-threshold`, up to 1. Pure concrete code costs nothing, and code whose effectfulness reaches the threshold costs its whole distance. A component above the line costs its distance whatever its effects.
- Each component counts as much as the declarations it holds, Nc, so a namespace with one type does not weigh as much as one with two hundred.
- Components with an undefined distance are left out. Without any, the score is `-`.

In the example under [Usage](#usage), `Pure` costs nothing because it has no effects, `Store` costs its full distance of 1 over its 2 declarations, and `App` is on the main sequence. That gives 100 × (1 − 2/5) = 60. Under `classic`, `Pure` costs its distance too, and the score is 20.

The score measures only what these metrics measure: how well each component's abstractness matches its stability. It says nothing about complexity, duplication or tests. Components hidden with `--exclude` are left out of it.

## Identifying problematic design patterns

The two corners furthest from the main sequence are where the design problems are. The tool puts a component in a zone when its D is beyond the distance threshold, 0.5 by default, and it lies in that corner.

### The Zone of Pain

The bottom left corner, near (0, 0), holds components that are **stable and concrete**. Much depends on them, but they offer no abstractions, so dependents are bound to their implementation. Any change ripples out to all of them, so the components become rigid and painful to change. A database schema or a concrete data-access class that the whole application uses is the typical example.

Not everything here is a problem. Martin points out that a stable, concrete component that rarely changes, such as `String`, does no harm. In functional code that is the common case: a module of pure functions or immutable records behaves like `String`, because it has no reason to change other than its own logic. What makes stable, concrete code risky is side effects, such as I/O, mutable state or the clock, which tie it to things outside the program that do change.

So under the default `functional` profile, a component is only in the Zone of Pain when its effectfulness, E, is also beyond the effect threshold, 0.25 by default. Under `--profile classic`, effects are ignored and every stable, concrete component far from the main sequence is in the zone, as in Martin's original definition. [What counts as effectful](#what-counts-as-effectful) lists the signals the tool looks for, and [functional-abstractness.md](https://github.com/shazmodan/fsharp-ballast/blob/main/functional-abstractness.md) gives the reasoning.

To get a component out of the Zone of Pain, move its side effects to the edge of the program so the component keeps the pure logic, or give dependents abstractions to use, such as interfaces or function types, instead of its concrete code.

#### Example: an order store in the Zone of Pain

Here `Shop.Orders` holds the order type, the code that reads and writes orders as files, and the workflow that places an order. Billing, shipping and the application all use it, and it uses nothing else in the solution, so it is stable. Everything in it is concrete, and two of its three declarations touch the file system, the clock or a random number generator:

```fsharp
namespace Shop.Orders

open System
open System.IO
open System.Text.Json

type Order =
    { Id: int
      Customer: string
      Total: decimal
      PlacedAt: DateTime }

module OrderStore =
    let private path (id: int) = Path.Combine("orders", $"{id}.json")

    let load (id: int) : Order =
        JsonSerializer.Deserialize<Order>(File.ReadAllText(path id))

    let save (order: Order) : unit =
        File.WriteAllText(path order.Id, JsonSerializer.Serialize order)

module OrderService =
    let place (customer: string) (total: decimal) : Order =
        let order =
            { Id = Random.Shared.Next()
              Customer = customer
              Total = total
              PlacedAt = DateTime.Now }
        OrderStore.save order
        order

namespace Shop.Billing

open Shop.Orders

module Invoice =
    let forOrder (id: int) : string =
        let order = OrderStore.load id
        $"Invoice for {order.Customer}: {order.Total}"

namespace Shop.Shipping

open Shop.Orders

module Label =
    let forOrder (id: int) : string =
        let order = OrderStore.load id
        $"Ship to {order.Customer}, placed {order.PlacedAt:d}"

namespace Shop.App

open Shop.Orders

module Main =
    let run () =
        let order = OrderService.place "Ada" 42m
        printfn "%s" (Shop.Billing.Invoice.forOrder order.Id)
        printfn "%s" (Shop.Shipping.Label.forOrder order.Id)
```

```
Component            Nc  Na  Ca  Ce      A      I      D      E   Data  Zone
Shop::Shop.Orders     3   0   3   0  0.000  0.000  1.000  0.667  0.333  pain
Shop::Shop.Billing    1   0   1   1  0.000  0.500  0.500  0.000  0.000
Shop::Shop.Shipping   1   0   1   1  0.000  0.500  0.500  0.000  0.000
Shop::Shop.App        1   0   0   1  0.000  1.000  0.000  1.000  0.000
```

Billing and shipping are bound to a file layout they never asked for. Moving orders to a database, or testing an invoice without a disk, means changing `Shop.Orders` and everything that calls `OrderStore.load`.

The fix applies both remedies. `Shop.Orders` keeps the data and the pure logic, and states what it needs from storage as a record of functions. Billing and shipping take an `Order` instead of loading one. The file I/O, the clock and the random ID move to `Shop.App`, the edge of the program, which builds the real store and passes values in:

```fsharp
namespace Shop.Orders

open System

type Order =
    { Id: int
      Customer: string
      Total: decimal
      PlacedAt: DateTime }

// The contract: what order code needs from storage, as functions.
type OrderStore =
    { Load: int -> Order
      Save: Order -> unit }

module Order =
    let create (id: int) (placedAt: DateTime) (customer: string) (total: decimal) : Order =
        { Id = id
          Customer = customer
          Total = total
          PlacedAt = placedAt }

namespace Shop.Billing

open Shop.Orders

module Invoice =
    let forOrder (order: Order) : string =
        $"Invoice for {order.Customer}: {order.Total}"

namespace Shop.Shipping

open Shop.Orders

module Label =
    let forOrder (order: Order) : string =
        $"Ship to {order.Customer}, placed {order.PlacedAt:d}"

namespace Shop.App

open System
open System.IO
open System.Text.Json
open Shop.Orders

// The implementation of the contract lives at the edge.
module FileOrderStore =
    let private path (id: int) = Path.Combine("orders", $"{id}.json")

    let store: OrderStore =
        { Load = fun id -> JsonSerializer.Deserialize<Order>(File.ReadAllText(path id))
          Save = fun order -> File.WriteAllText(path order.Id, JsonSerializer.Serialize order) }

module Main =
    let run () =
        let store = FileOrderStore.store
        let order = Order.create (Random.Shared.Next()) DateTime.Now "Ada" 42m
        store.Save order
        printfn "%s" (Shop.Billing.Invoice.forOrder (store.Load order.Id))
        printfn "%s" (Shop.Shipping.Label.forOrder (store.Load order.Id))
```

```
Component            Nc  Na  Ca  Ce      A      I      D      E   Data  Zone
Shop::Shop.Orders     3   1   4   0  0.333  0.000  0.667  0.000  0.333
Shop::Shop.Billing    1   0   1   1  0.000  0.500  0.500  0.000  0.000
Shop::Shop.Shipping   1   0   1   1  0.000  0.500  0.500  0.000  0.000
Shop::Shop.App        2   0   0   2  0.000  1.000  0.000  1.000  0.000
```

`Shop.Orders` is still stable, and even more depended on, but it is no longer in the Zone of Pain. The `OrderStore` record raises its abstractness, and with the effects gone its effectfulness drops to 0, so what is left behaves like `String`: it only changes when the order rules do. A distance of 0.667 is acceptable for pure code like this. The effects now sit in `Shop.App`, which is unstable and concrete, on the main sequence, where change is cheap because nothing depends on it. Swapping the file store for a database, or for an in-memory store in a test, is a new `OrderStore` value and touches neither billing nor shipping.

Under `--profile classic` the record of functions does not count as abstract and effects are ignored, so `Shop.Orders` stays in the zone there. To satisfy that profile too, the contract would have to be an interface.

### The Zone of Uselessness

The top right corner, near (1, 1), holds components that are **abstract and unstable**. They declare interfaces or other abstractions, but nothing depends on them, while they depend on others. Abstractions nobody uses add indirection without benefit. They are often left over from a design that changed, or written for flexibility that never came.

To get a component out of the Zone of Uselessness, remove the abstractions nothing implements or uses, merge the rest into the component that uses them, or, if they are meant to be shared, make them depend on less so that they become stable.

#### Example: notification contracts in the Zone of Uselessness

Here `Shop.Notifications` was written ahead of need, for a time when the shop might send texts as well as emails, format messages in several ways and retry failed sends. It holds three contracts and no implementation. It depends on `Shop.Orders`, and the only thing that depends on it is the one email sender in `Shop.App`:

```fsharp
namespace Shop.Orders

type Order =
    { Id: int
      Customer: string
      Total: decimal }

namespace Shop.Notifications

open System
open Shop.Orders

type Notifier = { Send: Order -> unit }

type MessageFormatter = Order -> string

type RetryPolicy = int -> TimeSpan option

namespace Shop.App

open Shop.Orders
open Shop.Notifications

module Email =
    let notifier: Notifier =
        { Send = fun order -> printfn "To %s: thanks for order %d" order.Customer order.Id }

    let confirm (order: Order) : unit = notifier.Send order

module Main =
    let run () =
        Email.confirm { Id = 1; Customer = "Ada"; Total = 42m }
```

```
Component                 Nc  Na  Ca  Ce      A      I      D      E   Data  Zone
Shop::Shop.Orders          1   0   4   0  0.000  0.000  1.000  0.000  1.000
Shop::Shop.Notifications   3   3   1   2  1.000  0.667  0.667  0.000  0.000  uselessness
Shop::Shop.App             2   0   0   2  0.000  1.000  0.000  1.000  0.000
```

`Shop.Notifications` is fully abstract, but nothing needs it to be. Nothing implements `MessageFormatter` or `RetryPolicy`, and `Notifier` has a single implementation and a single user. Every reader still has to follow the indirection, and a change to `Order` can still ripple through contracts that do nothing.

The fix applies the first two remedies. The two contracts nothing uses are deleted, and `Notifier`, which is worth keeping so a test can send notifications to a list instead of to customers, moves into `Shop.App`, next to the code that implements and uses it:

```fsharp
namespace Shop.Orders

type Order =
    { Id: int
      Customer: string
      Total: decimal }

namespace Shop.App

open Shop.Orders

// The one contract that is used, next to its implementation and its user.
type Notifier = { Send: Order -> unit }

module Email =
    let notifier: Notifier =
        { Send = fun order -> printfn "To %s: thanks for order %d" order.Customer order.Id }

    let confirm (order: Order) : unit = notifier.Send order

module Main =
    let run () =
        Email.confirm { Id = 1; Customer = "Ada"; Total = 42m }
```

```
Component          Nc  Na  Ca  Ce      A      I      D      E   Data  Zone
Shop::Shop.Orders   1   0   3   0  0.000  0.000  1.000  0.000  1.000
Shop::Shop.App      3   1   0   3  0.333  1.000  0.333  0.667  0.000
```

The component is gone, and so is the zone. `Shop.App` is unstable and mostly concrete, close to the main sequence, and its one abstraction is there because it is used. `Shop.Orders` is far from the main sequence but pure data, so it is not in the Zone of Pain, as the previous example explains. If a second application later needs to send notifications, that is the time to move `Notifier` into a shared component, and to keep that component free of other dependencies so it is stable.

Under `--profile classic`, records of functions and function types are not abstract, so `Shop.Notifications` is not flagged at all there. The functional profile is what makes unused function contracts visible.

The HTML report lists every component beyond the distance threshold, with advice for its position.

## What the numbers mean

For each component:

| Column | Meaning |
| --- | --- |
| Nc | Declarations counted: types, and modules that contain values or functions |
| Na | How many of those are abstract |
| Ca | Afferent coupling: declarations outside the component that depend on it |
| Ce | Efferent coupling: declarations inside the component that depend on something outside it |
| A | Abstractness, `Na / Nc`. 0 is fully concrete, 1 fully abstract |
| I | Instability, `Ce / (Ca + Ce)`. 0 is maximally stable, 1 maximally unstable |
| D | Distance from the main sequence, `abs(A + I - 1)`. 0 is ideal |
| E | Effectfulness: share of counted declarations that are concrete and have side effects (see below) |
| Data | Share of counted declarations that are concrete records, unions or enums |
| Zone | `pain` or `uselessness` when D is beyond the distance threshold, as described in [Identifying problematic design patterns](#identifying-problematic-design-patterns) |

A value is shown as `-` when it is undefined. Instability needs at least one dependency in or out, and abstractness needs at least one counted declaration. Undefined distances are left out of the mean.

### What counts as abstract

With the default `functional` profile, these count as abstract: interfaces, abstract classes, type abbreviations of function types such as `type Clock = unit -> DateTime`, records whose fields are all functions, delegates, and free-monad instruction unions such as `ReadUser of UserId * (User -> 'next)`. With `--profile classic`, only interfaces and abstract classes do, which matches object-oriented tools.

#### F# examples

Each comment gives the classification under `functional`, then under `classic`. Every example was checked by running the tool on it.

Abstract under both profiles:

```fsharp
// 1. An interface. Abstract / abstract.
type IUserStore =
    abstract Find: int -> string option
    abstract Save: int -> string -> unit

// 2. An abstract class, even with some implemented members. Abstract / abstract.
[<AbstractClass>]
type Shape() =
    abstract Area: float
    member shape.Describe() = $"Area {shape.Area}"
```

Abstract only under `functional`, because a function type is the functional way to state a contract:

```fsharp
// 3. An abbreviation of a function type. Abstract / not counted.
type Clock = unit -> System.DateTime

// 4. A record whose fields are all functions, a record of ports. Abstract / concrete.
type UserPorts =
    { Find: int -> string option
      Save: int -> string -> unit }

// 5. A delegate. Abstract / concrete.
type Validator = delegate of string -> bool

// 6. A free-monad instruction union. Every case ends in 'next, and at least one
//    case ends in a function returning it. Abstract / concrete.
type Instruction<'next> =
    | ReadUser of int * (string -> 'next)
    | WriteLog of string * 'next
```

Concrete under both profiles:

```fsharp
// 7. A record of data. Concrete, counted as data.
type User = { Id: int; Name: string }

// 8. A union of data. Concrete, counted as data.
type Payment =
    | Cash
    | Card of number: string

// 9. An enum. Concrete, counted as data.
type Level =
    | Low = 0
    | High = 1

// 10. A class with an implementation. Concrete, and effectful because of its mutable field.
type Counter() =
    let mutable count = 0
    member _.Increment() = count <- count + 1
    member _.Count = count

// 11. A module with functions. Concrete.
module Pricing =
    let discount (rate: decimal) (price: decimal) = price * (1m - rate)

// 12. A record that mixes data and functions. One plain field makes it concrete,
//     counted as data.
type Service =
    { Name: string
      Run: unit -> unit }

// 13. The program type that wraps instructions. Its Pure case ends in 'a, not
//     in a function, so it is concrete, counted as data.
type Program<'a> =
    | Free of Instruction<Program<'a>>
    | Pure of 'a

// 14. A union whose cases all end in 'next, but none in a function. Concrete,
//     counted as data.
type Step<'next> =
    | Start of 'next
    | Stop of 'next
```

Not counted under either profile, so they change neither Nc nor A:

```fsharp
// 15. An abbreviation of a type that is not a function.
type UserId = int

// 16. A unit of measure.
[<Measure>]
type cm

// 17. A module that only holds types. The module is not counted, but OrderId is
//     counted on its own as a concrete data type.
module Types =
    type OrderId = OrderId of int
```

C# follows the same rules: interfaces and abstract classes, including abstract records, are abstract under both profiles, while delegates and records whose positional parameters are all delegates, such as `record Repo(Func<int, string> Load)`, are abstract only under `functional`. A static class counts like an F# module: it is a concrete declaration if it has members, and is not counted if it only holds nested types. Records and enums count as data.

#### C# examples

As with F#, each comment gives the classification under `functional`, then under `classic`, and every example was checked by running the tool on it.

Abstract under both profiles:

```csharp
// 1. An interface. Abstract / abstract.
public interface IUserStore
{
    string? Find(int id);
    void Save(int id, string name);
}

// 2. An interface with a default implementation. Still abstract / abstract.
public interface IGreeter
{
    string Name { get; }
    string Greet() => $"Hello {Name}";
}

// 3. An abstract class, even with some implemented members. Abstract / abstract.
public abstract class Shape
{
    public abstract double Area { get; }
    public string Describe() => $"Area {Area}";
}

// 4. An abstract record. Abstract / abstract.
public abstract record Event(DateTime At);
```

Abstract only under `functional`, because a function type is the functional way to state a contract:

```csharp
// 5. A delegate. Abstract / concrete.
public delegate bool Validator(string value);

// 6. A record whose positional parameters are all delegates, a record of ports.
//    Abstract / concrete.
public record UserPorts(Func<int, string?> Find, Action<int, string> Save);
```

Concrete under both profiles:

```csharp
// 7. A record of data. Concrete, counted as data.
public record User(int Id, string Name);

// 8. A record struct. Concrete, counted as data.
public readonly record struct Point(int X, int Y);

// 9. An enum. Concrete, counted as data.
public enum Level { Low, High }

// 10. A class that implements an abstraction. Concrete.
public sealed class Circle(double radius) : Shape
{
    public override double Area => Math.PI * radius * radius;
}

// 11. A static class with methods, the C# counterpart of a module. Concrete.
public static class Pricing
{
    public static decimal Discount(decimal rate, decimal price) => price * (1 - rate);
}

// 12. A class with mutable state. Concrete, and effectful because of its
//     non-readonly field and void method.
public class Counter
{
    private int count;
    public void Increment() => count++;
    public int Count => count;
}

// 13. A plain struct. Concrete, but not counted as data, because only records
//     and enums are. Init-only properties are not mutable state.
public struct Size
{
    public int Width { get; init; }
    public int Height { get; init; }
}

// 14. A record that mixes data and delegates. One plain parameter makes it
//     concrete, counted as data.
public record Service(string Name, Action Run);

// 15. A record whose delegates are properties in its body rather than positional
//     parameters. Only positional parameters are looked at, so it is concrete,
//     counted as data.
public record Handlers
{
    public required Func<int, string> Load { get; init; }
}
```

Not counted under either profile, so they change neither Nc nor A:

```csharp
// 16. A static class that only holds types. The static class is not counted,
//     but OrderId is counted on its own as a concrete data type.
public static class Types
{
    public record OrderId(int Value);
}

// 17. A using alias. It declares no type, so there is nothing to count. That
//     holds for an alias of a delegate type such as Func<DateTime> too, unlike
//     F#'s type Clock = unit -> DateTime.
using UserId = int;
```

### What counts as effectful

F# and C# don't track side effects, so the tool looks for signals in each concrete declaration's own members:

- a function or method that returns `unit` or `void`
- a function or method that returns `Async`, `Task` or `ValueTask`
- an F# module function that takes `()`, such as `let now () = ...`
- mutable state: `let mutable`, `mutable` record fields, `ref` cells, settable properties and non-readonly fields, except on attribute classes, whose settable properties are named arguments
- a use of an effectful framework API: `System.IO` (except `Path`), `System.Net`, data access, a member of `Console`, `Random`, `Environment` (except `NewLine`), `Thread`, `Stopwatch` or `Process`, `DateTime.Now`, `Guid.NewGuid`, or F#'s `printf` family

One signal is enough to make a declaration effectful. Interfaces and other abstractions are never effectful, because hiding an effect behind one is exactly the point. Effects are not inherited: calling an effectful module does not make the caller effectful.

### What counts as a dependency

A declaration depends on another when its code names it, or uses one of its members, union cases, fields or active patterns. Types that are only inferred are included too, through the signatures of named functions and values. Unused `open` declarations create no dependency.

In C#, a type depends on whatever its code names or uses, including base types, attributes, `typeof`, `nameof`, extension methods and the inferred types of `var` and lambda parameters. Members the compiler calls without the code naming them count too: implicit conversions, operators, `foreach` enumerators, `await` awaiters, collection-initializer `Add` methods and `Deconstruct`. `using` directives and documentation comments create no dependency, and generated code is left out.

In F#, every source file of the project is analysed, also when its extension is not `.fs` in lower case, such as `.FS` or `.fsx`.

Dependencies on the .NET libraries and FSharp.Core never count. Dependencies on NuGet packages count only with `--include-external`.

In a mixed solution, F# and C# projects can reference each other in either direction. Nothing is built in your project folders, and dependencies across the language boundary count like any other. When a C# project references an F# project, the F# project is compiled to a temporary file that is deleted afterwards. A use of a union case from C# counts as a use of the union.

## Use in CI

```
fsharp-ballast MySolution.sln --fail-on-zone pain --format html --output metrics.html
```

| Exit code | Meaning |
| --- | --- |
| 0 | Success |
| 1 | A component's distance exceeds `--max-distance`, a component is in a zone named by `--fail-on-zone`, or the balance score is below `--min-score`. The report is still written, and the components are listed on standard error |
| 2 | Invalid arguments, or the analysis failed: a project could not be loaded or has compile errors |

## Azure DevOps mode

With `--ado-url`, the tool finds and analyses repositories on an Azure DevOps Server 2022 itself, instead of analysing one path. This is intended for a scheduled pipeline.

```
fsharp-ballast --ado-url https://ado.example/DefaultCollection --output ballast.json
```

The URL is a **collection**, such as `https://ado.example/DefaultCollection`, which covers every project in it, or a **project**, such as `https://ado.example/DefaultCollection/Shop`, which covers only that project. The tool asks the REST API for the repositories under the URL. Disabled and empty ones are reported as skipped. For each repository it lists the files through the API and finds every `.sln` and `.slnx`. A repository with none is skipped without being cloned. A repository with solutions is shallow-cloned once, and each solution is analysed. The whole run produces **one JSON document**, described under [Output](#output-and-exit-codes).

### Filter

`repos.json` limits which repositories are analysed. Give it with `--filter <file>`, or put it in the current folder, where it is picked up as `./repos.json` and its full path is printed. Without a filter, every repository under the URL is analysed.

```json
[
  { "name": "Orders" },
  { "name": "Shop-*" },
  { "name": "Common", "project": "Finance" },
  { "name": "Billing", "path": "src/Billing.sln", "branch": "release" }
]
```

| Field | Meaning |
| --- | --- |
| `name` | The repository name. Case is ignored, and `*` and `?` are wildcards |
| `project` | Optional. The project name, with the same matching, to tell apart same-named repositories in different projects |
| `path` | Optional. The `.sln`, `.slnx`, `.fsproj` or `.csproj` to analyse, relative to the repository root, instead of the solutions found |
| `branch` | Optional. The branch to use instead of the default branch |

A repository matched by several entries takes the first. An entry without wildcards that matches no repository is reported as `NOT FOUND` and gives exit code 2, so typos are noticed.

### Options

| Option | Meaning |
| --- | --- |
| `--ado-url <url>` | The collection or project URL. Cannot be combined with a path, `--format` or `--output`; reports are always JSON |
| `--filter <file>` | The filter (default: `./repos.json` when it exists) |
| `--output <file>` | Write the run's document to this file. Missing folders are created |
| `--publish-url <url>` | Send the run's document to this http(s) URL, once, at the end of the run |
| `--publish-method <put\|post>` | The HTTP method for `--publish-url` (default: `put`). Any response other than 2xx counts as a failure |
| `--token-env <name>` | The environment variable that holds a personal access token for the API and for cloning (default: `BALLAST_PAT`). If the default variable is not set, no token is sent |
| `--publish-token-env <name>` | The environment variable that holds a token for `--publish-url`, which then must be https. Without it, the document is published without authentication; the Azure DevOps token is never sent to the publish URL |
| `--work-dir <dir>` | Clone into `<dir>/<project>_<repo>` and keep the clones. A clone left there by an earlier run is replaced. A folder with that name that the tool did not make is left alone, and that repository fails (default: a temporary folder, with each clone deleted once its repository is done) |

You need at least one of `--output` and `--publish-url`; `--format` cannot be used, as the document is always JSON. All the analysis options, such as `--level`, `--profile`, `--exclude`, `--max-distance`, `--fail-on-zone` and `--min-score`, apply to every solution. A token from someone who can read the repositories (scope *Code: Read*) is enough. Git must be on `PATH`. If a project restores packages from a private Azure Artifacts feed, authenticate NuGet in the pipeline first, for example with the `NuGetAuthenticate` task.

### Security

- Tokens are sent as Basic authentication, and only over https.
- The Azure DevOps token goes only to the `--ado-url` server. A repository whose clone URL from the API points to another server is not cloned.
- Neither git nor the HTTP client follows redirects.
- Tokens reach git through its environment, never its command line. They are removed from the tool's own environment before any project is restored or evaluated, and they never appear in the output. On Linux this is best effort: the operating system's copy of the starting environment stays readable by processes of the same user.
- Symlinks in the repositories are checked out as plain files, and solution paths must stay inside the repository.
- Names and messages from the server or the repositories are printed with control characters replaced and `##` broken up, so they cannot issue Azure Pipelines logging commands.
- Clone folders are named after the project and repository, made safe. Two repositories whose safe names would be the same fail instead of sharing a folder.

Analysing a project runs `dotnet restore` and MSBuild evaluation, and those can run code from the repository. Point `--ado-url` and the filter only at repositories whose contents you trust as much as the pipeline that runs the tool. Take `repos.json` from a protected branch, never from the content of a pull request.

### Output and exit codes

The tool prints one line per solution: `OK`, `GATE` (a gate tripped) or `FAILED` with the reason. A repository that is disabled, empty or has no solution prints `SKIPPED` with the reason. One failure does not stop the rest. Exit codes:
- 2 if any repository or solution failed (to list, clone, analyse or publish), if a filter entry found nothing, or if the arguments or the filter are invalid;
- otherwise 1 if any solution tripped `--max-distance`, `--fail-on-zone` or `--min-score`;
- otherwise 0.

The document is written and sent at the end of the run even when some repositories failed, so it always shows the whole run; the exit code still reports the failure. If writing or sending it fails, the exit code is 2.

```json
{
  "adoUrl": "https://ado.example/DefaultCollection",
  "analysedAt": "2026-12-14T08:00:00+00:00",
  "level": "namespace", "profile": "functional", "distanceThreshold": 0.5,
  "summary": { "repositories": 2, "solutions": 2, "ok": 1, "gate": 0, "failed": 1, "skipped": 1, "balanceScore": 72 },
  "notFound": [],
  "repositories": [
    { "project": "Shop", "repository": "Orders", "url": "https://ado.example/DefaultCollection/Shop/_git/Orders",
      "branch": "main", "commit": "0123abcd", "status": "failed", "reason": null, "balanceScore": 72,
      "solutions": [
        { "solution": "src/Orders.sln", "status": "ok", "reason": null,
          "components": [ … ], "summary": { … }, "recommendations": { … } },
        { "solution": "Build.slnx", "status": "failed", "reason": "Project Build has compile errors: …",
          "components": null, "summary": null } ] },
    { "project": "Shop", "repository": "Docs", "url": "…", "branch": "main", "commit": null,
      "status": "skipped", "reason": "no .sln or .slnx", "balanceScore": null, "solutions": [] }
  ]
}
```

- Every selected repository is listed with a `status`: `ok`, `gate`, `failed` or `skipped`. A repository with solutions takes the worst status of its solutions. A repository that failed or was skipped before any analysis has a `reason` and no solutions.
- Each analysed solution has the same `components`, `summary` and `recommendations` as the JSON report for a single path. A `gate` solution's `reason` names the components that tripped the gate, or the score below `--min-score`. `recommendations` is left out with `--no-recommendations`.
- `summary` counts the repositories, the solution entries, and statuses. The status counts cover each solution, plus each repository that failed or was skipped before any analysis, so `ok + gate + failed + skipped` can be more than `solutions`.
- `balanceScore` is given for each repository, over the components of its analysed solutions, and in `summary` for the whole run. Each project counts once, identified by the path of its project file, so two different projects with the same name both count. A project that is in several solutions of one repository takes its numbers from the solution where the most depends on it, that is where its Ca, summed over its components, is highest; of two the same, from the one whose path sorts first. A repository with no analysed solution has `null`. With `--min-score`, a solution below it gets the status `gate`.
- Strings from the server and the repositories are redacted and escaped: `<`, `>`, `&`, quotes and non-ASCII characters are written as `\u` escapes, so the document is safe to show in a web page. URLs are written without user info, query or fragment.
- A plain http `--publish-url` is allowed without a token, with a warning that the document is sent unencrypted.
- `notFound` lists the filter entries without wildcards that matched no repository.

[`docs/azure-pipelines.example.yml`](docs/azure-pipelines.example.yml) is an example pipeline that publishes the reports as a pipeline artifact.

## Limitations

- One configuration and one target framework are analysed per run, so code in inactive `#if` branches is not seen.
- Dependencies created only through reflection are not seen.
- Signature files (`.fsi`) are not analysed separately and do not count as abstraction.
- A type that is never named or bound, such as the type of an intermediate expression, does not create a dependency.
- Effects are found by heuristics, so some pure code is called effectful, such as a pure `let empty () = ...` factory, and some effectful code is missed, such as a call to an effectful library the tool doesn't know. An effect passed in as a function parameter is invisible by design.
- Effects inside lambdas and local functions count toward the declaration that contains them.
- In C#, LINQ query syntax (`from … select`) and the `Dispose` call behind a pattern-based `using` create no dependency.
- A C# component's project name is its assembly name, which is normally the same as the project name.

## Publishing

Releases go to nuget.org from GitHub Actions ([publish.yml](https://github.com/shazmodan/fsharp-ballast/blob/main/.github/workflows/publish.yml)) with [Trusted Publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing): no API key is stored. The publish job gets a short-lived GitHub OIDC token and exchanges it for a nuget.org key that is valid for one hour. It runs no repository code: the package is built and tested in earlier jobs and handed over as an artifact.

One-time setup:

1. On nuget.org, open your user menu, then **Trusted Publishing**, and add a policy: repository owner `shazmodan`, repository `fsharp-ballast`, workflow file `publish.yml` (the file name only), environment `nuget`.
2. In the GitHub repository, open **Settings → Environments** and create the environment `nuget`:
   - Under deployment branches and tags, allow only tags matching `v*`.
   - Add a **required reviewer** (yourself). Every release then waits for your approval. With more than one maintainer, also turn on *Prevent self-review*.
   - Add a secret `NUGET_USER`: your nuget.org profile name, not your email address.
3. Under **Settings → Rules → Rulesets**, add a tag ruleset for `v*` that restricts creation, update and deletion to you, and protect `main` so changes arrive through reviewed pull requests.

Why the approval matters: the nuget.org policy trusts whatever `publish.yml` the tagged commit contains. Anyone who can push a tag could tag a commit with an edited workflow that skips the checks. The workflow refuses tags that are not on `main`, but only the required reviewer and the tag ruleset stop an edited workflow. Before approving a run, check that the tag points at the commit on `main` you meant to release.

To release, set `<Version>` in [Ballast.Cli.fsproj](https://github.com/shazmodan/fsharp-ballast/blob/main/src/Ballast.Cli/Ballast.Cli.fsproj), merge it to `main`, then tag that commit and push the tag:

```
git tag v0.3.0
git push origin v0.3.0
```

The workflow fails if the tag does not equal `v<Version>`. After the package is pushed, it creates a GitHub release for the tag with the package attached. A version on nuget.org can be unlisted but never replaced, so every release needs a new version number.

## License

MIT. See [LICENSE](https://github.com/shazmodan/fsharp-ballast/blob/main/LICENSE).
