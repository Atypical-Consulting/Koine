parser grammar KoineParser;

options { tokenVocab=KoineLexer; }

// ============================================================================
// Koine parser. Produces a parse tree consumed by KoineModelBuilderVisitor,
// which builds the target-agnostic semantic model in Ast/.
// ============================================================================

// ---- Top level -------------------------------------------------------------

// A program is a set of bounded contexts plus an optional strategic context map (R14.1).
program        : programMember* EOF ;

programMember  : contextDecl | contextMapDecl ;

// An optional `version <Int>` clause stamps the context's evolution generation (R15.1).
contextDecl    : CONTEXT Identifier ( VERSION IntLiteral )? LBRACE contextMember* RBRACE ;

// A context holds imports, modules, types, behavioral declarations (specs, services,
// policies), read-side declarations (read models, queries), and integration-event
// publish/subscribe wiring (R14.3).
contextMember  : importDecl
               | moduleDecl
               | typeDecl
               | specDecl
               | serviceDecl
               | policyDecl
               | readmodelDecl
               | queryDecl
               | publishDecl
               | subscribeDecl
               ;

// ---- Context map & integration-event wiring (R14) --------------------------

// A top-level strategic map of directed relationships between bounded contexts.
contextMapDecl : CONTEXTMAP LBRACE relationDecl* RBRACE ;

// `Up -> Down : role` (directed) or `A <-> B : role` (bidirectional). A shared-kernel
// relation may carry a type list; an anti-corruption-layer relation an acl mapping block.
relationDecl   : typeName relationArrow typeName COLON relationRole
                 ( sharedKernelBlock | aclBlock )? ;

relationArrow  : RARROW | BIARROW ;

// The single authoritative enumeration of context-map roles. The hyphenated
// roles (shared-kernel, customer-supplier, anti-corruption-layer, open-host,
// published-language) are contextual keywords whose hyphen is legal ONLY here.
relationRole   : PARTNERSHIP
               | SHARED_KERNEL
               | CUSTOMER_SUPPLIER
               | CONFORMIST
               | ANTI_CORRUPTION
               | OPEN_HOST
               | PUBLISHED_LANGUAGE ;

// The `shared-kernel` keyword is the relation role; the block is just the brace-delimited
// type list that follows it (a non-kernel role carrying this block is a validator error).
sharedKernelBlock : LBRACE typeName ( COMMA typeName )* COMMA? RBRACE ;

aclBlock          : ACL LBRACE aclMapping+ RBRACE ;

aclMapping        : qualifiedType RARROW qualifiedType ;

qualifiedType     : typeName DOT typeName ;

// `publishes OrderPlaced` / `subscribes Sales.OrderPlaced` (R14.3).
publishDecl    : PUBLISHES typeName ;

subscribeDecl  : SUBSCRIBES typeName DOT typeName ;

// ---- Imports & modules (R13.2 / R13.3) -------------------------------------

// `import Context.{ A, B }` (named) or `import Context.*` (wildcard).
importDecl     : IMPORT typeName DOT ( LBRACE typeName ( COMMA typeName )* RBRACE | STAR ) ;

// A module groups types into a `<Context>.<Module>` sub-namespace; modules may nest.
moduleDecl     : MODULE Identifier LBRACE moduleMember* RBRACE ;

moduleMember   : typeDecl | moduleDecl ;

typeDecl       : valueDecl
               | quantityDecl
               | entityDecl
               | aggregateDecl
               | enumDecl
               | eventDecl
               | integrationEventDecl
               ;

// A published-language integration event (R14.3): an immutable, cross-boundary contract.
// Parsed as a typeDecl so it works at context and module scope (inheriting ModulePath).
integrationEventDecl : annotation* INTEGRATION EVENT Identifier LBRACE member* RBRACE ;

// An evolution annotation on a type or field (R15.1): `@since(2)` records the version a
// member appeared, `@deprecated("reason")` marks one slated for removal. The name is an
// ordinary identifier (no new keyword), so `since`/`deprecated` stay usable as field names.
annotation     : AT Identifier ( LPAREN ( IntLiteral | StringLiteral ) RPAREN )? ;

// ---- Specifications, services, policies (R10) ------------------------------

// A named, reusable boolean specification over a target type.
specDecl       : SPEC Identifier ON typeName ASSIGN expression ;

// A service holds pure domain operations (R10) and/or application use cases (R12.2).
serviceDecl    : SERVICE Identifier LBRACE serviceMember* RBRACE ;

serviceMember  : operationDecl | usecaseDecl ;

operationDecl  : OPERATION Identifier LPAREN paramList? RPAREN COLON typeRef ( ASSIGN expression )? ;

// An application use case: typed inputs and an optional output (R12.2).
usecaseDecl    : USECASE Identifier LPAREN paramList? RPAREN ( COLON typeRef )? ;

// ---- Read models & queries (R12.3 / R12.4) ---------------------------------

// A flat DTO projected from a source type. A field is either a direct name
// (resolved from the source) or a typed, derived projection.
readmodelDecl  : READMODEL Identifier FROM typeName LBRACE readmodelField* RBRACE ;

readmodelField : softName ( COLON typeRef ASSIGN expression )? ;

// A query object: typed criteria over a read model, single or list result. Leading
// annotations carry the optional HTTP surface (`@route(...)`, `@get`, `@auth(...)`).
queryDecl      : annotation* QUERY Identifier LPAREN paramList? RPAREN COLON typeRef ;

// A policy: react to a domain event with a command on another aggregate (a seam).
policyDecl     : POLICY Identifier WHEN Identifier THEN policyReaction ;

policyReaction : typeName DOT softName ( LPAREN policyArgList? RPAREN )? ;

policyArgList  : policyArg ( COMMA policyArg )* ;

policyArg      : softName COLON expression ;

// ---- Type declarations -----------------------------------------------------

valueDecl      : annotation* VALUE Identifier LBRACE member* invariant* RBRACE ;

// A quantity: a value object combining a numeric amount with a unit (an enum),
// emitted with unit-checked arithmetic. Mirrors valueDecl's body.
quantityDecl   : annotation* QUANTITY Identifier LBRACE member* invariant* RBRACE ;

entityDecl     : annotation* ENTITY Identifier IDENTIFIED BY Identifier identityStrategy?
                 LBRACE member* invariant* statesDecl* commandDecl* factoryDecl* RBRACE ;

// How an identity is generated and typed (R11.1). Absent => the default Guid wrapper.
identityStrategy : AS ( GUID
                      | SEQUENCE
                      | NATURAL LPAREN typeName RPAREN ) ;

// ---- State machine (legal transitions of an enum-typed lifecycle field) -----

statesDecl     : STATES softName LBRACE stateRule* RBRACE ;

stateRule      : Identifier ( RARROW Identifier ( COMMA Identifier )* )? ( WHEN expression )? ;

// ---- Commands (state-changing operations on an entity) ---------------------

// Leading annotations carry the optional HTTP surface (`@route(...)`, `@put`, `@auth(...)`).
commandDecl    : annotation* COMMAND Identifier ( LPAREN paramList? RPAREN )? ( COLON typeRef )? LBRACE commandStmt* RBRACE ;

paramList      : param ( COMMA param )* ;

param          : softName COLON typeRef ;

commandStmt    : requiresClause
               | transition
               | emitClause
               | publishClause
               | resultClause
               ;

requiresClause : REQUIRES expression StringLiteral? ;

resultClause   : RESULT expression ;                          // `result VoucherId.New()` — hands a value back to the caller

transition     : softName RARROW expression ;                  // `status -> Placed`

emitClause     : EMIT Identifier ( LPAREN emitArgList? RPAREN )? ;   // `emit OrderPlaced(orderId: id)`

// R19 — the verb form of the context-level `publishes X`: publishes an INTEGRATION event
// (a published-language contract leaving the context), where `emit` records an intra-aggregate
// DOMAIN event. Reuses emitArgList: the payload syntax is identical.
publishClause  : PUBLISH Identifier ( LPAREN emitArgList? RPAREN )? ;  // `publish OrderPlaced(orderId: id)`

emitArgList    : emitArg ( COMMA emitArg )* ;

emitArg        : softName COLON expression ;

// ---- Factories (intention-revealing creation of an aggregate root) ----------

factoryDecl    : annotation* CREATE Identifier ( LPAREN paramList? RPAREN )? LBRACE factoryStmt* RBRACE ;

factoryStmt    : requiresClause
               | initialization
               | emitClause
               ;

initialization : softName RARROW expression ;                  // `total -> lines.sum(...)` (same `->` as transition; distinct AST node + R8.2 checks key off the enclosing `create {}` block)

// `versioned` marks the root for optimistic concurrency (R11.4).
aggregateDecl  : annotation* AGGREGATE Identifier ROOT Identifier VERSIONED? LBRACE aggregateMember* RBRACE ;

// An aggregate holds its nested types, aggregate-scoped specifications, and an
// optional repository declaration (R11.3).
aggregateMember : typeDecl | specDecl | repositoryDecl ;

// ---- Repositories (R11.3) --------------------------------------------------

// At most one `operations:` clause, declared first, then any number of finders.
// (A second/misplaced clause is a syntax error rather than a silent last-wins.)
repositoryDecl   : REPOSITORY LBRACE operationsClause? finderDecl* RBRACE ;

// Which mutating operations the repository exposes: `operations: add, getById`.
operationsClause : OPERATIONS COLON Identifier ( COMMA Identifier )* ;

// A declarative finder: `find byCustomer(customer: CustomerId): List<Order>`.
finderDecl       : FIND Identifier LPAREN paramList? RPAREN COLON typeRef ;

// An enumeration. Members may carry associated constant data when the enum
// declares a signature: `enum Currency(symbol: String, decimals: Int) { EUR("€", 2) }`.
// Members are separated by whitespace or optional commas (both `A, B` and `A B`).
enumDecl       : annotation* ENUM Identifier ( LPAREN paramList? RPAREN )? LBRACE enumMember ( COMMA? enumMember )* COMMA? RBRACE ;

enumMember     : Identifier ( LPAREN ( expression ( COMMA expression )* )? RPAREN )? ;

// A domain event: an immutable record of something that happened. Fields only.
eventDecl      : annotation* EVENT Identifier LBRACE member* RBRACE ;

// ---- Members & invariants --------------------------------------------------

// A trailing optional comma lets members be separated by whitespace or commas (`a: T, b: U`),
// matching enumDecl; a doubled comma stays a syntax error. (#1839)
member         : annotation* softName COLON typeRef ( ASSIGN expression )? COMMA? ;

// A type reference: `T`, `T?` (optional), `List<T>`, `Set<T>`, `Map<K,V>`, and a
// dotted cross-context qualifier `Context.T` (R13.2).
typeRef        : ( typeName DOT )? typeName ( LT typeRef ( COMMA typeRef )? GT )? QUESTION? ;

// Soft keywords. A MEMBER NAME (declared, accessed via `.`, or a lambda
// parameter) may be (almost) any keyword — its position is unambiguous. A bare
// LEADING expression identifier additionally admits `when` (which only acts as
// the infix guard operator after a condExpr); `if/then/else` stay reserved
// there. A TYPE name is a declaration keyword. `matches`/`invariant` stay fully
// reserved (lexer mode / declaration ambiguity).
softName       : Identifier | declKeyword | WHEN | IF | THEN | ELSE ;
exprName       : Identifier | declKeyword | WHEN ;
typeName       : Identifier | declKeyword ;
declKeyword    : CONTEXT | VALUE | QUANTITY | ENTITY | AGGREGATE | ENUM | IDENTIFIED | BY | ROOT | COMMAND | REQUIRES | RESULT | EVENT | EMIT | STATES | CREATE | SPEC | ON | SERVICE | OPERATION | POLICY | AS | NATURAL | SEQUENCE | GUID | VERSIONED | REPOSITORY | OPERATIONS | FIND | USECASE | READMODEL | FROM | QUERY | IMPORT | MODULE | ACL | INTEGRATION | PUBLISH | PUBLISHES | SUBSCRIBES | VERSION | LET | IN ;

invariant      : INVARIANT expression StringLiteral? ;

// ---- Expression sublanguage (small, pure, no statements/IO) ----------------
// Precedence climbs from lowest (when-guard) to highest (postfix/primary).

expression     : letExpr ;

// R-let — expression-local bindings, the new lowest-precedence layer. The whole
// `let ... in body` is itself an expression, so it nests anywhere a value is
// expected. Every existing expression still reduces through the `guardExpr`
// fall-through, so no existing input changes shape.
letExpr        : LET letBinding ( COMMA letBinding )* IN letExpr   // `let x = e, y = e in body`
               | guardExpr
               ;

// A binding name uses softName (so it may shadow a keyword-named member, like a
// lambda param); its value is a full expression so nested lets compose.
letBinding     : softName ASSIGN expression ;

guardExpr      : condExpr ( WHEN condExpr )? ;                  // `<expr> when <cond>`

condExpr       : IF condExpr THEN condExpr ELSE condExpr        // `if c then a else b`
               | coalesceExpr
               ;

coalesceExpr   : orExpr ( COALESCE orExpr )* ;                  // `nickname ?? name`

orExpr         : andExpr ( OR andExpr )* ;

andExpr        : equalityExpr ( AND equalityExpr )* ;

equalityExpr   : relationalExpr ( ( EQ | NEQ ) relationalExpr )* ;

relationalExpr : matchExpr ( ( LT | LE | GT | GE ) matchExpr )* ;

matchExpr      : additiveExpr ( MATCHES Regex )? ;             // `raw matches /.../`

additiveExpr   : multiplicativeExpr ( ( PLUS | MINUS ) multiplicativeExpr )* ;

multiplicativeExpr : unaryExpr ( ( STAR | SLASH ) unaryExpr )* ;

unaryExpr      : ( NOT | MINUS ) unaryExpr
               | postfixExpr
               ;

// member access (lines.isEmpty) and operation calls (lines.all(l => l.qty > 0)).
// The member/op name after `.` may be a soft keyword (e.g. `inner.value`).
postfixExpr    : primary ( DOT softName ( LPAREN argList? RPAREN )? )* ;

argList        : argument ( COMMA argument )* ;

argument       : lambda
               | expression
               ;

lambda         : softName ARROW expression ;                   // `l => l.quantity > 0`

primary        : literal
               | exprName
               | LPAREN expression RPAREN
               ;

literal        : DecimalLiteral
               | IntLiteral
               | StringLiteral
               | BoolLiteral
               ;
