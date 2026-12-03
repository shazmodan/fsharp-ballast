namespace Chain.Core

type Order = { Id: int }

module Order =
    let create id : Order = { Id = id }

type Shape =
    | Circle of radius: int
    | Square of side: int

type Choice<'t> =
    | Chosen of 't
    | Missing of string

exception Rejected of string

type IStore =
    abstract Find: int -> Order
