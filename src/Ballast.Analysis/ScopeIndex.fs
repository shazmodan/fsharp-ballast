module Ballast.Analysis.ScopeIndex

open FSharp.Compiler.Syntax
open FSharp.Compiler.Text

type ScopeKind =
    | TypeScope
    | ModuleScope

type Scope =
    { Name: string
      Kind: ScopeKind
      Range: range }

type ScopeIndex =
    private
        { Scopes: Scope list
          /// The members of types and the let bindings of types and modules, with their whole code.
          Members: (string * range) list
          Opens: range list }

let private dotted (names: LongIdent) =
    names |> List.map (fun name -> name.idText) |> String.concat "."

let private qualified path name =
    if path = "" then dotted name else path + "." + dotted name

let private isAugmentation (SynTypeDefn(typeRepr = representation)) =
    match representation with
    | SynTypeDefnRepr.ObjectModel(kind = SynTypeDefnKind.Augmentation _) -> true
    | _ -> false

let private typeName (SynTypeDefn(typeInfo = SynComponentInfo(longId = name))) = dotted name

let private typesDeclaredIn (declarations: SynModuleDecl list) =
    declarations
    |> List.collect (fun declaration ->
        match declaration with
        | SynModuleDecl.Types(definitions, _) ->
            definitions |> List.filter (isAugmentation >> not) |> List.map typeName
        | _ -> [])

let rec private scopesIn path (declarations: SynModuleDecl list) =
    let declaredHere = typesDeclaredIn declarations

    // An augmentation of a type declared alongside it is intrinsic and belongs to that type.
    // Anything else is an optional extension, which belongs to the enclosing module.
    let hasOwnScope definition =
        not (isAugmentation definition) || List.contains (typeName definition) declaredHere

    declarations
    |> List.collect (fun declaration ->
        match declaration with
        | SynModuleDecl.NestedModule(moduleInfo = SynComponentInfo(longId = name); decls = nested; range = range) ->
            let modulePath = qualified path name
            { Name = modulePath; Kind = ModuleScope; Range = range } :: scopesIn modulePath nested
        | SynModuleDecl.Types(definitions, _) ->
            definitions
            |> List.filter hasOwnScope
            |> List.map (fun (SynTypeDefn(typeInfo = SynComponentInfo(longId = name); range = range)) ->
                { Name = qualified path name
                  Kind = TypeScope
                  Range = range })
        | SynModuleDecl.Exception(
            exnDefn = SynExceptionDefn(
                exnRepr = SynExceptionDefnRepr(caseName = SynUnionCase(ident = SynIdent(name, _)))
            )
            range = range) ->
            [ { Name = qualified path [ name ]
                Kind = TypeScope
                Range = range } ]
        | _ -> [])

let rec private boundName (pattern: SynPat) =
    match pattern with
    | SynPat.Named(ident = SynIdent(name, _)) -> name.idText
    | SynPat.LongIdent(longDotId = SynLongIdent(id = names)) -> (List.last names).idText
    | SynPat.Typed(pat = inner)
    | SynPat.Attrib(pat = inner)
    | SynPat.Paren(pat = inner) -> boundName inner
    | _ -> ""

let private ofBinding (SynBinding(headPat = pattern) as binding) = boundName pattern, binding.RangeOfBindingWithRhs

let rec private membersOf (definitions: SynMemberDefn list) =
    definitions
    |> List.collect (fun definition ->
        match definition with
        | SynMemberDefn.Member(memberDefn = binding) -> [ ofBinding binding ]
        | SynMemberDefn.GetSetMember(memberDefnForGet = getter; memberDefnForSet = setter) ->
            Option.toList getter @ Option.toList setter |> List.map ofBinding
        | SynMemberDefn.LetBindings(bindings = bindings) -> bindings |> List.map ofBinding
        | SynMemberDefn.AutoProperty(ident = name; range = range) -> [ name.idText, range ]
        | SynMemberDefn.Interface(members = Some members) -> membersOf members
        | _ -> [])

let rec private membersIn (declarations: SynModuleDecl list) =
    declarations
    |> List.collect (fun declaration ->
        match declaration with
        | SynModuleDecl.Let(bindings = bindings) -> bindings |> List.map ofBinding
        | SynModuleDecl.NestedModule(decls = nested) -> membersIn nested
        | SynModuleDecl.Types(definitions, _) ->
            definitions
            |> List.collect (fun (SynTypeDefn(typeRepr = representation; members = members)) ->
                match representation with
                | SynTypeDefnRepr.ObjectModel(members = inner) -> membersOf inner @ membersOf members
                | _ -> membersOf members)
        | SynModuleDecl.Exception(exnDefn = SynExceptionDefn(members = members)) -> membersOf members
        | _ -> [])

let rec private opensIn (declarations: SynModuleDecl list) =
    declarations
    |> List.collect (fun declaration ->
        match declaration with
        | SynModuleDecl.Open(_, range) -> [ range ]
        | SynModuleDecl.NestedModule(decls = nested) -> opensIn nested
        | _ -> [])

/// Whether a file has code. Those that the SDK writes to obj only have attributes on `do ()`.
let hasCode (tree: ParsedInput) : bool =
    let rec isNothing (expression: SynExpr) =
        match expression with
        | SynExpr.Const(constant = SynConst.Unit) -> true
        | SynExpr.Do(expr = inner)
        | SynExpr.Paren(expr = inner) -> isNothing inner
        | _ -> false

    let isCode (declaration: SynModuleDecl) =
        match declaration with
        | SynModuleDecl.Open _
        | SynModuleDecl.Attributes _
        | SynModuleDecl.HashDirective _ -> false
        | SynModuleDecl.Expr(expr = expression) -> not (isNothing expression)
        | _ -> true

    match tree with
    | ParsedInput.ImplFile(ParsedImplFileInput(contents = contents)) ->
        contents |> List.exists (fun (SynModuleOrNamespace(decls = declarations)) -> declarations |> List.exists isCode)
    | ParsedInput.SigFile _ -> false

let ofParseTree (tree: ParsedInput) : ScopeIndex =
    match tree with
    | ParsedInput.ImplFile(ParsedImplFileInput(contents = contents)) ->
        { Scopes =
            contents
            |> List.collect (fun (SynModuleOrNamespace(longId = name; kind = kind; decls = declarations; range = range)) ->
                let path = if kind.IsGlobalNamespace then "" else dotted name

                if kind.IsModule then
                    { Name = path; Kind = ModuleScope; Range = range } :: scopesIn path declarations
                else
                    scopesIn path declarations)
          Members = contents |> List.collect (fun (SynModuleOrNamespace(decls = declarations)) -> membersIn declarations)
          Opens = contents |> List.collect (fun (SynModuleOrNamespace(decls = declarations)) -> opensIn declarations) }
    | ParsedInput.SigFile _ -> { Scopes = []; Members = []; Opens = [] }

let enclosing (index: ScopeIndex) (location: range) : Scope option =
    match index.Scopes |> List.filter (fun scope -> Range.rangeContainsRange scope.Range location) with
    | [] -> None
    | containing -> Some(containing |> List.maxBy (fun scope -> scope.Range.StartLine, scope.Range.StartColumn))

/// The member or let binding around a place, or "" for code outside of them, such as a do binding.
let enclosingMember (index: ScopeIndex) (location: range) : string =
    index.Members
    |> List.tryFind (fun (_, range) -> Range.rangeContainsRange range location)
    |> Option.map fst
    |> Option.defaultValue ""

let isInOpen (index: ScopeIndex) (location: range) : bool =
    index.Opens |> List.exists (fun openRange -> Range.rangeContainsRange openRange location)
