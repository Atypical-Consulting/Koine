namespace Koine.Compiler.Diagnostics;

/// <summary>
/// The thematic grouping a diagnostic code belongs to. Mirrors the section comments in
/// <see cref="DiagnosticCodes"/> so tooling can present and filter codes by area.
/// </summary>
public enum DiagnosticCategory
{
    Syntax,
    Declarations,
    Expressions,
    Determinism,
    Invariants,
    Optionality,
    Commands,
    Events,
    StateMachines,
    Factories,
    ValueObjects,
    Specs,
    Services,
    Policies,
    Identity,
    Cqrs,
    MultiFile,
    ContextMaps,
    Versioning,
    References,
    Extensions,
    Targets,
}

/// <summary>
/// Static, target-agnostic metadata for a diagnostic code: its stable <see cref="Id"/>
/// (<c>KOIxxxx</c>), a short <see cref="Title"/>, a <see cref="MessageFormat"/>, the
/// <see cref="Category"/> it belongs to, and the <see cref="DefaultSeverity"/> it is raised with.
/// </summary>
public sealed record DiagnosticDescriptor(
    string Id,
    string Title,
    string MessageFormat,
    DiagnosticCategory Category,
    DiagnosticSeverity DefaultSeverity);

/// <summary>
/// The single catalogue of stable diagnostic codes (<c>KOIxxxx</c>). Codes are
/// referenced in docs and tests and never reused; every diagnostic the compiler
/// emits carries one. <see cref="Catalogue"/> maps each code to a
/// <see cref="DiagnosticDescriptor"/> and is asserted (uniqueness + completeness) by a test.
/// </summary>
public static class DiagnosticCodes
{
    // ---- Syntax (KOI0001–0099) --------------------------------------------
    public const string SyntaxError = "KOI0001";
    public const string ReservedWordInDeclarationName = "KOI0002";

    // ---- Declarations & names (KOI0100–0199) ------------------------------
    public const string UnknownType = "KOI0101";
    public const string DuplicateType = "KOI0102";
    public const string DuplicateMember = "KOI0103";
    public const string DuplicateEnumMember = "KOI0104";
    public const string UnknownAggregateRoot = "KOI0105";
    public const string UnknownEnumMemberForType = "KOI0106";
    public const string GenericArity = "KOI0107";
    public const string ReservedGeneratedMember = "KOI0108";
    public const string AggregateNameMatchesRoot = "KOI0109";
    public const string DerivedMemberCycle = "KOI0110";

    // ---- Expressions & references (KOI0200–0299) --------------------------
    public const string UnknownField = "KOI0201";
    public const string UnknownMember = "KOI0202";
    public const string UnknownStringOperation = "KOI0203";
    public const string UnknownCollectionOperation = "KOI0204";
    public const string UnknownOperation = "KOI0205";
    public const string StringOperationOnNonString = "KOI0206";
    public const string CollectionOperationOnNonCollection = "KOI0207";
    public const string OperationArgument = "KOI0208";
    public const string IncompatibleConditionalBranches = "KOI0209";
    public const string IncomparableTypes = "KOI0210";
    public const string RelationalOnNonOrderable = "KOI0211";
    public const string AggregateSelector = "KOI0212";
    public const string AmbiguousEnumMember = "KOI0213";
    public const string DuplicateLetBinding = "KOI0214";
    public const string ValueObjectScalarArithmetic = "KOI0215";
    public const string ValueObjectScalarArithmeticNoNumericField = "KOI0216";
    public const string NumericNarrowingConversion = "KOI0217";
    public const string QuantityTypeMismatch = "KOI0218";
    public const string ValueObjectTypeMismatch = "KOI0219";
    public const string EntityOperandArithmetic = "KOI0220";
    public const string ValueObjectMulDivMismatch = "KOI0221";
    public const string UnaryOperandTypeMismatch = "KOI0222";

    // ---- Determinism / value rules (KOI0300–0399) -------------------------
    public const string NowAsStoredDefault = "KOI0301";

    // ---- Invariant satisfiability (KOI0310–0319) --------------------------
    public const string ContradictoryInvariant = "KOI0310";
    public const string InvertedBound = "KOI0311";
    public const string BoundOutsideConstraint = "KOI0312";
    public const string UnsatisfiableInvariantPair = "KOI0313";

    // ---- Optionality (KOI0400–0499) ---------------------------------------
    public const string OptionalAssignedToNonOptional = "KOI0401";
    public const string OptionalDereference = "KOI0402";
    public const string PresenceOnNonOptional = "KOI0403";
    public const string AggregateSelectorOptional = "KOI0404";

    // ---- Commands & transitions (KOI0500–0599) ----------------------------
    public const string InvalidTransitionTarget = "KOI0501";
    public const string TransitionTypeMismatch = "KOI0502";
    public const string DuplicateCommand = "KOI0503";
    public const string DuplicateParameter = "KOI0504";
    public const string CommandNameCollision = "KOI0505";
    public const string ResultWithoutReturnType = "KOI0506";
    public const string MissingCommandResult = "KOI0507";
    public const string CommandResultMismatch = "KOI0508";

    // ---- Domain events (KOI0600–0699) -------------------------------------
    public const string UnknownEvent = "KOI0601";
    public const string EmitPayloadMismatch = "KOI0602";
    public const string ReservedEventField = "KOI0603";
    public const string EmitOutsideRoot = "KOI0604";

    // ---- State machines (KOI0700–0799) ------------------------------------
    public const string InvalidStatesBinding = "KOI0701";
    public const string UnknownState = "KOI0702";
    public const string UnreachableTransition = "KOI0703";
    public const string DuplicateStatesBlock = "KOI0704";

    // ---- Factories (KOI0800–0899) -----------------------------------------
    public const string DuplicateFactory = "KOI0801";
    public const string FactoryNameCollision = "KOI0802";
    public const string InvalidInitializationTarget = "KOI0803";
    public const string InitializationTypeMismatch = "KOI0804";
    public const string DuplicateInitialization = "KOI0805";
    public const string UninitializedFactoryField = "KOI0806";
    public const string ReservedFactoryParameter = "KOI0807";
    public const string FactoryNeedsGeneratableIdentity = "KOI0808";
    public const string AmbiguousFactoryIdentity = "KOI0809";

    // ---- Richer value objects (KOI0900–0999) ------------------------------
    public const string EnumMemberArity = "KOI0901";
    public const string EnumMemberArgType = "KOI0902";
    public const string EnumReservedAssociatedField = "KOI0903";
    public const string QuantityUnitCardinality = "KOI0904";
    public const string QuantityAmountCardinality = "KOI0905";
    public const string QuantityMemberNotAllowed = "KOI0906";
    public const string RangeNotOrderable = "KOI0907";
    public const string ReservedTypeName = "KOI0908";
    public const string EnumAssociatedFieldType = "KOI0909";
    public const string ReservedEnumMember = "KOI0910";
    public const string EnumMemberCamelCaseCollision = "KOI0911";

    // ---- Specifications (KOI1000–1009) ------------------------------------
    public const string SpecUnknownTarget = "KOI1001";
    public const string SpecTargetMismatch = "KOI1002";
    public const string SpecCycle = "KOI1003";
    public const string SpecNotBoolean = "KOI1004";
    public const string DuplicateSpec = "KOI1005";
    public const string SpecCallTargetMismatch = "KOI1006";
    public const string DuplicateSpecPredicate = "KOI1007";

    // ---- Domain services (KOI1020–1029) -----------------------------------
    public const string ServiceReturnMismatch = "KOI1020";
    public const string DuplicateOperation = "KOI1021";
    public const string DuplicateService = "KOI1022";

    // ---- Policies (KOI1030–1039) ------------------------------------------
    public const string PolicyUnknownEvent = "KOI1030";
    public const string PolicyUnknownTarget = "KOI1031";
    public const string PolicyUnknownCommand = "KOI1032";
    public const string PolicyArgMismatch = "KOI1033";
    public const string PolicyArgType = "KOI1034";
    public const string DuplicatePolicy = "KOI1035";

    // ---- Identity, repositories, concurrency (KOI1100–1199) ---------------
    public const string NaturalIdBackingType = "KOI1101";
    public const string UnknownRepositoryOperation = "KOI1102";
    public const string FinderResultType = "KOI1103";
    public const string DuplicateFinder = "KOI1104";
    public const string ReservedVersionMember = "KOI1105";
    public const string FinderNameCollision = "KOI1106";
    public const string ReservedFinderParameter = "KOI1107";
    public const string IdentityNotHashCompatible = "KOI1108";

    // ---- Application services, read models, CQRS (KOI1200–1299) -----------
    public const string DuplicateUseCase = "KOI1201";
    public const string ReadModelUnknownSource = "KOI1202";
    public const string ReadModelUnknownField = "KOI1203";
    public const string ReadModelFieldTypeMismatch = "KOI1204";
    public const string DuplicateReadModelField = "KOI1205";
    public const string QueryResultNotReadModel = "KOI1206";
    public const string ReservedRecordMember = "KOI1207";
    public const string InvalidRouteOverride = "KOI1208";
    public const string MultipleVerbAnnotations = "KOI1209";
    public const string EmptyAuthRole = "KOI1210";
    public const string DuplicateApiRoute = "KOI1211";
    public const string DuplicateApiAnnotation = "KOI1212";
    public const string VerbAnnotationArgument = "KOI1213";
    public const string VersionAnnotationOnCommand = "KOI1214";
    public const string UnboundRouteToken = "KOI1215";

    // ---- Multi-file, imports, modules (KOI1300–1399) ----------------------
    public const string UnknownContext = "KOI1301";
    public const string NotExported = "KOI1302";
    public const string UnimportedReference = "KOI1303";
    public const string AmbiguousReference = "KOI1304";
    public const string ModuleNameCollision = "KOI1305";

    // ---- Context maps, shared kernel, ACL, integration events (KOI1400–1499) ----
    public const string ContextMapUnknownContext = "KOI1401";
    public const string DuplicateContextRelation = "KOI1402";
    public const string SelfRelation = "KOI1403";
    public const string AclDirectUpstreamReference = "KOI1404";
    public const string SharedTypesOnNonKernel = "KOI1405";
    public const string UnknownSharedKernelType = "KOI1406";
    public const string AclOnNonAclRole = "KOI1407";
    public const string AclMappingType = "KOI1408";
    public const string IntegrationEventLeaksInternals = "KOI1409";
    public const string UnknownPublishedEvent = "KOI1410";
    public const string DuplicatePublish = "KOI1411";
    public const string SubscribeUnknownContext = "KOI1412";
    public const string SubscribeNotPublished = "KOI1413";
    public const string SubscribeNoRelation = "KOI1414";
    public const string DuplicateSubscribe = "KOI1415";
    public const string SharedKernelTypeConflict = "KOI1416";
    public const string SubscribeHandlerNameCollision = "KOI1417";
    public const string SharedKernelNotShareable = "KOI1418";
    public const string AmbiguousMultiOwnerReference = "KOI1419";
    public const string PublishUnknownIntegrationEvent = "KOI1420";
    public const string PublishNotDeclared = "KOI1421";
    public const string PublishOutsideRoot = "KOI1422";

    // ---- Model versioning & evolution (KOI1500–1599) ----------------------
    public const string AnnotationVersionAboveContext = "KOI1501";
    public const string PublishedTypeRemoved = "KOI1510";
    public const string PublishedFieldRemoved = "KOI1511";
    public const string PublishedFieldTypeChanged = "KOI1512";
    public const string PublishedFieldNowRequired = "KOI1513";
    public const string PublishedRequiredFieldAdded = "KOI1514";
    public const string PublishedMemberRenamed = "KOI1515";
    public const string PublishedEnumMemberRemoved = "KOI1516";
    public const string PublishedEventShapeChanged = "KOI1517";

    // ---- DDD reference discipline (KOI1600–1699) --------------------------
    public const string ValueObjectReferencesEntity = "KOI1601";
    public const string EntityReferencesForeignAggregate = "KOI1602";
    public const string CommandParameterReferencesEntity = "KOI1603";
    public const string DomainEventReferencesEntity = "KOI1604";
    public const string EntityFieldReferencesMessageType = "KOI1605";

    // ---- Constant-foldable default/derived expressions (KOI1606–1609) -----
    public const string DivisionByZeroInConstantDefault = "KOI1606";

    // ---- Target capabilities (KOI1700–1799) --------------------------------
    // Raised by KoineCompiler for the target being built, from the emitter's own
    // IEmitter.UnsupportedConstructs declaration (issue #2221, ADR 0033).
    public const string ConstructUnsupportedByTarget = "KOI1701";

    // ---- Extension manifests, koine-extension.json (KOI5000–5099) ---------
    // Raised by Extensions/ExtensionManifestValidator and ExtensionLoader (issue #1937), not by the
    // model compiler: they describe an extension folder, not .koi source.
    public const string ExtensionIdMismatch = "KOI5001";
    public const string ExtensionVersionNotSemver = "KOI5002";
    public const string ExtensionPathEscapes = "KOI5003";
    public const string ExtensionUnknownCommand = "KOI5004";
    public const string ExtensionSettingNotNamespaced = "KOI5005";
    public const string ExtensionUnsupportedContribution = "KOI5006";
    public const string ExtensionDuplicateContribution = "KOI5007";
    public const string ExtensionUnknownCapability = "KOI5008";
    public const string ExtensionManifestMalformed = "KOI5009";
    public const string ExtensionInvalidValue = "KOI5010";
    public const string ExtensionPathMissing = "KOI5011";
    public const string ExtensionCapabilityInvalidScope = "KOI5012";
    public const string ExtensionApiVersionUnsupported = "KOI5013";

    // Template-pack emit targets (issue #1938, ADR 0032). A separate sub-range so the manifest's own
    // codes above can keep growing without colliding.
    public const string ExtensionEmitTargetCollision = "KOI5050";
    public const string TemplatePackTemplateError = "KOI5051";
    public const string TemplatePackOutputPathEscapes = "KOI5052";

    // Helper: build a descriptor that carries the existing one-line description into both Title and
    // MessageFormat, so no information is lost while the richer shape is adopted incrementally.
    private static DiagnosticDescriptor D(
        string id, string description, DiagnosticCategory category, DiagnosticSeverity severity) =>
        new(id, description, description, category, severity);

    /// <summary>
    /// Every code with its descriptor (Id, Title, MessageFormat, Category, DefaultSeverity).
    /// Tested for uniqueness/coverage and for the severity each code is actually raised with.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, DiagnosticDescriptor> Catalogue =
        new Dictionary<string, DiagnosticDescriptor>
        {
            // ---- Syntax -------------------------------------------------------
            [SyntaxError] = D(SyntaxError, "Syntax error.", DiagnosticCategory.Syntax, DiagnosticSeverity.Error),
            [ReservedWordInDeclarationName] = D(ReservedWordInDeclarationName, "A Koine keyword was used where a plain identifier (a declaration name) is required.", DiagnosticCategory.Syntax, DiagnosticSeverity.Error),

            // ---- Declarations & names ----------------------------------------
            [UnknownType] = D(UnknownType, "Reference to a type that is not declared or built in.", DiagnosticCategory.Declarations, DiagnosticSeverity.Error),
            [DuplicateType] = D(DuplicateType, "Two emittable types share a name.", DiagnosticCategory.Declarations, DiagnosticSeverity.Error),
            [DuplicateMember] = D(DuplicateMember, "A member name is declared more than once on a type.", DiagnosticCategory.Declarations, DiagnosticSeverity.Error),
            [DuplicateEnumMember] = D(DuplicateEnumMember, "An enum declares the same member twice.", DiagnosticCategory.Declarations, DiagnosticSeverity.Error),
            [UnknownAggregateRoot] = D(UnknownAggregateRoot, "An aggregate's root does not name a type declared inside it.", DiagnosticCategory.Declarations, DiagnosticSeverity.Error),
            [UnknownEnumMemberForType] = D(UnknownEnumMemberForType, "An enum-typed default names a member not in that enum.", DiagnosticCategory.Declarations, DiagnosticSeverity.Error),
            [GenericArity] = D(GenericArity, "A collection type has the wrong number of type arguments.", DiagnosticCategory.Declarations, DiagnosticSeverity.Error),
            [ReservedGeneratedMember] = D(ReservedGeneratedMember, "A value-object/entity member collides with a generated member (Id, Equals, GetHashCode, GetEqualityComponents).", DiagnosticCategory.Declarations, DiagnosticSeverity.Error),
            [AggregateNameMatchesRoot] = D(AggregateNameMatchesRoot, "An aggregate shares its name with its root entity; the boundary reads as more than its root when named distinctly.", DiagnosticCategory.Declarations, DiagnosticSeverity.Warning),
            [DerivedMemberCycle] = D(DerivedMemberCycle, "Derived members form a reference cycle; the generated accessors would recurse forever.", DiagnosticCategory.Declarations, DiagnosticSeverity.Error),

            // ---- Expressions & references ------------------------------------
            [UnknownField] = D(UnknownField, "An identifier resolves to no member, enum member, or built-in.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [UnknownMember] = D(UnknownMember, "A member access names something the receiver type does not have.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [UnknownStringOperation] = D(UnknownStringOperation, "An unknown operation was applied to a String.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [UnknownCollectionOperation] = D(UnknownCollectionOperation, "An unknown operation was applied to a collection.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [UnknownOperation] = D(UnknownOperation, "An unknown call operation was invoked.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [StringOperationOnNonString] = D(StringOperationOnNonString, "A string operation was applied to a non-string receiver.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [CollectionOperationOnNonCollection] = D(CollectionOperationOnNonCollection, "A collection operation was applied to a non-collection receiver.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [OperationArgument] = D(OperationArgument, "An operation received the wrong number or type of arguments.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [IncompatibleConditionalBranches] = D(IncompatibleConditionalBranches, "The two branches of a conditional have incompatible types.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [IncomparableTypes] = D(IncomparableTypes, "Two operands of a comparison are not comparable.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [RelationalOnNonOrderable] = D(RelationalOnNonOrderable, "A relational operator was applied to a non-orderable type.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [AggregateSelector] = D(AggregateSelector, "A sum/min/max selector has an unsupported result type.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [AmbiguousEnumMember] = D(AmbiguousEnumMember, "A bare enum member belongs to more than one enum; qualify it.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [DuplicateLetBinding] = D(DuplicateLetBinding, "A let binding name is declared more than once in the same let.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [ValueObjectScalarArithmetic] = D(ValueObjectScalarArithmetic, "A scalar was added to or subtracted from a value object, or a scalar was divided by a value object; a value object scales with '*'/'/', not '+'/'-', and never divides a scalar.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [ValueObjectScalarArithmeticNoNumericField] = D(ValueObjectScalarArithmeticNoNumericField, "A value object with no numeric (Int/Decimal) stored field was multiplied or divided by a scalar; there is no field to scale, so no target emits a scalar operator for it.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [NumericNarrowingConversion] = D(NumericNarrowingConversion, "A member's initializer — derived (computed) or a stored constant default — infers to a wider numeric type (Decimal) than its narrower declared type (Int); no target implicitly narrows Decimal to Int (C#'s CS0266 analogue) — declare the member Decimal, or keep the initializer integral.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [QuantityTypeMismatch] = D(QuantityTypeMismatch, "A binary '+' or '-' combines two quantity value objects of different declared types; quantities only add/subtract with another quantity of their OWN type (their unit-checked add/sub only accepts that type) — no target can lower a cross-type quantity operation.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [ValueObjectTypeMismatch] = D(ValueObjectTypeMismatch, "A binary '+' or '-' combines two value-like operands (a quantity and a plain value object, or two plain value objects) of different declared types; a value object's '+'/'-' only ever accepts another instance of its OWN declared type — no target can emit an operator for mismatched operand types.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [EntityOperandArithmetic] = D(EntityOperandArithmetic, "A binary '+', '-', '*', or '/' has an entity- (or aggregate-)typed operand; entities never have a generated arithmetic operator, regardless of what the other operand is (another entity of the same or a different type, a value object, or a scalar) — no target can lower it.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [ValueObjectMulDivMismatch] = D(ValueObjectMulDivMismatch, "A binary '*' or '/' combines two value-like operands (two quantities, a quantity and a plain value object, or two plain value objects); no target ever generates a '*'/'/' operator between two value-like operands, even of the SAME declared type.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),
            [UnaryOperandTypeMismatch] = D(UnaryOperandTypeMismatch, "A unary '!' operand is not Bool, or a unary '-' operand is not Int/Decimal (optionally-wrapped in either case); no target has an operator for the actual operand type.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),

            // ---- Determinism / value rules -----------------------------------
            [NowAsStoredDefault] = D(NowAsStoredDefault, "'now' cannot be used as a stored (constructor) default.", DiagnosticCategory.Determinism, DiagnosticSeverity.Error),

            // ---- Invariant satisfiability ------------------------------------
            [ContradictoryInvariant] = D(ContradictoryInvariant, "An invariant condition is a constant that can never hold (always false).", DiagnosticCategory.Invariants, DiagnosticSeverity.Warning),
            [InvertedBound] = D(InvertedBound, "A field's inclusive bounds are inverted: the lower bound exceeds the upper bound.", DiagnosticCategory.Invariants, DiagnosticSeverity.Warning),
            [BoundOutsideConstraint] = D(BoundOutsideConstraint, "A field's constant default lies outside the range its invariants require.", DiagnosticCategory.Invariants, DiagnosticSeverity.Warning),
            [UnsatisfiableInvariantPair] = D(UnsatisfiableInvariantPair, "Two bounds on the same field cannot both hold; their intersection is empty.", DiagnosticCategory.Invariants, DiagnosticSeverity.Warning),

            // ---- Optionality -------------------------------------------------
            [OptionalAssignedToNonOptional] = D(OptionalAssignedToNonOptional, "An optional value was assigned to a non-optional field.", DiagnosticCategory.Optionality, DiagnosticSeverity.Error),
            [OptionalDereference] = D(OptionalDereference, "An optional value may be null at the point it is used.", DiagnosticCategory.Optionality, DiagnosticSeverity.Error),
            [PresenceOnNonOptional] = D(PresenceOnNonOptional, "A presence check was applied to a non-optional value.", DiagnosticCategory.Optionality, DiagnosticSeverity.Error),
            [AggregateSelectorOptional] = D(AggregateSelectorOptional, "A sum/min/max selector's inferred type is optional.", DiagnosticCategory.Optionality, DiagnosticSeverity.Error),

            // ---- Commands & transitions --------------------------------------
            [InvalidTransitionTarget] = D(InvalidTransitionTarget, "A state transition targets something that is not a mutable field.", DiagnosticCategory.Commands, DiagnosticSeverity.Error),
            [TransitionTypeMismatch] = D(TransitionTypeMismatch, "A state transition assigns a value of an incompatible type.", DiagnosticCategory.Commands, DiagnosticSeverity.Error),
            [DuplicateCommand] = D(DuplicateCommand, "An entity declares the same command name more than once.", DiagnosticCategory.Commands, DiagnosticSeverity.Error),
            [DuplicateParameter] = D(DuplicateParameter, "A command declares the same parameter name more than once.", DiagnosticCategory.Commands, DiagnosticSeverity.Error),
            [CommandNameCollision] = D(CommandNameCollision, "A command's name collides with a property of the entity.", DiagnosticCategory.Commands, DiagnosticSeverity.Error),
            [ResultWithoutReturnType] = D(ResultWithoutReturnType, "A command has a 'result' clause but declares no return type.", DiagnosticCategory.Commands, DiagnosticSeverity.Error),
            [MissingCommandResult] = D(MissingCommandResult, "A command that declares a return type must have exactly one 'result' clause.", DiagnosticCategory.Commands, DiagnosticSeverity.Error),
            [CommandResultMismatch] = D(CommandResultMismatch, "A command's 'result' expression is not assignable to its declared return type.", DiagnosticCategory.Commands, DiagnosticSeverity.Error),

            // ---- Domain events -----------------------------------------------
            [UnknownEvent] = D(UnknownEvent, "An emit references a type that is not a declared event.", DiagnosticCategory.Events, DiagnosticSeverity.Error),
            [EmitPayloadMismatch] = D(EmitPayloadMismatch, "An emit's payload does not match the event's declared fields.", DiagnosticCategory.Events, DiagnosticSeverity.Error),
            [ReservedEventField] = D(ReservedEventField, "An event field collides with the reserved 'OccurredOn' metadata property.", DiagnosticCategory.Events, DiagnosticSeverity.Error),
            [EmitOutsideRoot] = D(EmitOutsideRoot, "Events may only be emitted from the aggregate root.", DiagnosticCategory.Events, DiagnosticSeverity.Error),

            // ---- State machines ----------------------------------------------
            [InvalidStatesBinding] = D(InvalidStatesBinding, "A states block must bind to an enum-typed field of the entity.", DiagnosticCategory.StateMachines, DiagnosticSeverity.Error),
            [UnknownState] = D(UnknownState, "A state is not a member of the bound enum.", DiagnosticCategory.StateMachines, DiagnosticSeverity.Error),
            [UnreachableTransition] = D(UnreachableTransition, "A command transitions to a state no rule can reach.", DiagnosticCategory.StateMachines, DiagnosticSeverity.Error),
            [DuplicateStatesBlock] = D(DuplicateStatesBlock, "A field has more than one states block.", DiagnosticCategory.StateMachines, DiagnosticSeverity.Error),

            // ---- Factories ---------------------------------------------------
            [DuplicateFactory] = D(DuplicateFactory, "An entity declares the same factory name more than once.", DiagnosticCategory.Factories, DiagnosticSeverity.Error),
            [FactoryNameCollision] = D(FactoryNameCollision, "A factory's name collides with a property or command of the entity.", DiagnosticCategory.Factories, DiagnosticSeverity.Error),
            [InvalidInitializationTarget] = D(InvalidInitializationTarget, "A factory initialization targets something that is not a settable field.", DiagnosticCategory.Factories, DiagnosticSeverity.Error),
            [InitializationTypeMismatch] = D(InitializationTypeMismatch, "A factory initialization assigns a value of an incompatible type.", DiagnosticCategory.Factories, DiagnosticSeverity.Error),
            [DuplicateInitialization] = D(DuplicateInitialization, "A factory initializes the same field more than once.", DiagnosticCategory.Factories, DiagnosticSeverity.Error),
            [UninitializedFactoryField] = D(UninitializedFactoryField, "A factory leaves a required field uninitialized with no default.", DiagnosticCategory.Factories, DiagnosticSeverity.Warning),
            [ReservedFactoryParameter] = D(ReservedFactoryParameter, "A factory parameter uses the reserved name 'id' (the auto-generated identity).", DiagnosticCategory.Factories, DiagnosticSeverity.Error),
            [FactoryNeedsGeneratableIdentity] = D(FactoryNeedsGeneratableIdentity, "A `create` factory auto-generates the identity, but the entity's identity is a non-generatable (non-Guid) key and the factory does not take it as an explicit parameter.", DiagnosticCategory.Factories, DiagnosticSeverity.Error),
            [AmbiguousFactoryIdentity] = D(AmbiguousFactoryIdentity, "A `create` factory declares more than one parameter of the entity's identity type, so the explicit identity is ambiguous.", DiagnosticCategory.Factories, DiagnosticSeverity.Error),

            // ---- Richer value objects ----------------------------------------
            [EnumMemberArity] = D(EnumMemberArity, "An enum member's associated-value count does not match the enum's signature.", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),
            [EnumMemberArgType] = D(EnumMemberArgType, "An enum associated value is non-literal or has a type incompatible with its field.", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),
            [EnumReservedAssociatedField] = D(EnumReservedAssociatedField, "An associated-data field name collides with a generated smart-enum member.", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),
            [QuantityUnitCardinality] = D(QuantityUnitCardinality, "A quantity must declare exactly one enum-typed unit member.", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),
            [QuantityAmountCardinality] = D(QuantityAmountCardinality, "A quantity must declare exactly one numeric amount member.", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),
            [QuantityMemberNotAllowed] = D(QuantityMemberNotAllowed, "A quantity may declare only its amount and unit members.", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),
            [RangeNotOrderable] = D(RangeNotOrderable, "A Range's element type is not orderable (requires Int, Decimal, or Instant).", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),
            [ReservedTypeName] = D(ReservedTypeName, "A type uses a name reserved for a built-in generic (List/Set/Map/Range).", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),
            [EnumAssociatedFieldType] = D(EnumAssociatedFieldType, "An enum associated-data field must be String, Int, Decimal, or Bool.", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),
            [ReservedEnumMember] = D(ReservedEnumMember, "An enum member name collides with a generated smart-enum member (Name/Value/All/FromName/FromValue/TryFromName/TryFromValue/Match/Switch/ToString/Equals/GetHashCode).", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),
            [EnumMemberCamelCaseCollision] = D(EnumMemberCamelCaseCollision, "Two enum members differ only by leading-character case and would collapse to one Match/Switch parameter.", DiagnosticCategory.ValueObjects, DiagnosticSeverity.Error),

            // ---- Specifications ----------------------------------------------
            [SpecUnknownTarget] = D(SpecUnknownTarget, "A spec's target is not a declared value or entity type.", DiagnosticCategory.Specs, DiagnosticSeverity.Error),
            [SpecTargetMismatch] = D(SpecTargetMismatch, "A spec is referenced on a type that is not its declared target.", DiagnosticCategory.Specs, DiagnosticSeverity.Error),
            [SpecCycle] = D(SpecCycle, "Specs form a reference cycle (or a spec references itself).", DiagnosticCategory.Specs, DiagnosticSeverity.Error),
            [SpecNotBoolean] = D(SpecNotBoolean, "A spec's condition is not a boolean expression.", DiagnosticCategory.Specs, DiagnosticSeverity.Error),
            [DuplicateSpec] = D(DuplicateSpec, "A spec name duplicates another spec or a member of its target type.", DiagnosticCategory.Specs, DiagnosticSeverity.Error),
            [SpecCallTargetMismatch] = D(SpecCallTargetMismatch, "A spec is invoked as a call on a receiver whose type is not the spec's declared target.", DiagnosticCategory.Specs, DiagnosticSeverity.Error),
            [DuplicateSpecPredicate] = D(DuplicateSpecPredicate, "Two specs in the same context have names that normalize to the same emitted predicate.", DiagnosticCategory.Specs, DiagnosticSeverity.Error),

            // ---- Domain services ---------------------------------------------
            [ServiceReturnMismatch] = D(ServiceReturnMismatch, "An operation's body type is not assignable to its declared return type.", DiagnosticCategory.Services, DiagnosticSeverity.Error),
            [DuplicateOperation] = D(DuplicateOperation, "A service declares the same operation name more than once.", DiagnosticCategory.Services, DiagnosticSeverity.Error),
            [DuplicateService] = D(DuplicateService, "A context declares the same service name more than once.", DiagnosticCategory.Services, DiagnosticSeverity.Error),

            // ---- Policies ----------------------------------------------------
            [PolicyUnknownEvent] = D(PolicyUnknownEvent, "A policy's 'when' clause names a type that is not a declared event.", DiagnosticCategory.Policies, DiagnosticSeverity.Error),
            [PolicyUnknownTarget] = D(PolicyUnknownTarget, "A policy's 'then' clause targets an aggregate/entity that is not declared.", DiagnosticCategory.Policies, DiagnosticSeverity.Error),
            [PolicyUnknownCommand] = D(PolicyUnknownCommand, "A policy's 'then' clause names a command or factory the target's root does not declare.", DiagnosticCategory.Policies, DiagnosticSeverity.Error),
            [PolicyArgMismatch] = D(PolicyArgMismatch, "Policy reaction arguments do not match the target command's parameters.", DiagnosticCategory.Policies, DiagnosticSeverity.Error),
            [PolicyArgType] = D(PolicyArgType, "A policy reaction argument's value type is incompatible with the command parameter.", DiagnosticCategory.Policies, DiagnosticSeverity.Error),
            [DuplicatePolicy] = D(DuplicatePolicy, "Two policies in the same context share a name.", DiagnosticCategory.Policies, DiagnosticSeverity.Error),

            // ---- Identity, repositories, concurrency -------------------------
            [NaturalIdBackingType] = D(NaturalIdBackingType, "A natural identity's backing type must be String or Int.", DiagnosticCategory.Identity, DiagnosticSeverity.Error),
            [UnknownRepositoryOperation] = D(UnknownRepositoryOperation, "A repository 'operations' clause names an unknown operation keyword.", DiagnosticCategory.Identity, DiagnosticSeverity.Error),
            [FinderResultType] = D(FinderResultType, "A repository finder's result type must be the aggregate root or a list of it.", DiagnosticCategory.Identity, DiagnosticSeverity.Error),
            [DuplicateFinder] = D(DuplicateFinder, "A repository declares the same finder name more than once.", DiagnosticCategory.Identity, DiagnosticSeverity.Error),
            [ReservedVersionMember] = D(ReservedVersionMember, "A versioned aggregate's root declares a member that collides with the generated 'Version' token.", DiagnosticCategory.Identity, DiagnosticSeverity.Error),
            [FinderNameCollision] = D(FinderNameCollision, "A repository finder's name collides with a built-in operation method (getById/add/update/remove).", DiagnosticCategory.Identity, DiagnosticSeverity.Error),
            [ReservedFinderParameter] = D(ReservedFinderParameter, "A repository finder parameter uses the reserved name 'ct' (the generated CancellationToken).", DiagnosticCategory.Identity, DiagnosticSeverity.Error),
            [IdentityNotHashCompatible] = D(IdentityNotHashCompatible, "An entity's declared identity value object has a field that is not usable as a map/set key (a List/Set/Map, or a nested value object that itself is not hash-compatible).", DiagnosticCategory.Identity, DiagnosticSeverity.Error),

            // ---- Application services, read models, CQRS ---------------------
            [DuplicateUseCase] = D(DuplicateUseCase, "A service declares the same use-case name more than once.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [ReadModelUnknownSource] = D(ReadModelUnknownSource, "A read model's source is not a declared value or entity type.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [ReadModelUnknownField] = D(ReadModelUnknownField, "A read-model field names a member the source type does not have.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [ReadModelFieldTypeMismatch] = D(ReadModelFieldTypeMismatch, "A read-model projection's value type is incompatible with its declared field type.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [DuplicateReadModelField] = D(DuplicateReadModelField, "A read model declares the same field name more than once.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [QueryResultNotReadModel] = D(QueryResultNotReadModel, "A query's result type is not a declared read model (or a list of one).", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [ReservedRecordMember] = D(ReservedRecordMember, "A read-model field, query criterion, or event field collides with a record-synthesized member (Equals/GetHashCode/…).", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [InvalidRouteOverride] = D(InvalidRouteOverride, "A command's, query's or factory's '@route' names no path, or a malformed one: not absolute (it must start with '/'), containing whitespace or control characters, or with unbalanced, nested, or empty '{}' route parameters.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [MultipleVerbAnnotations] = D(MultipleVerbAnnotations, "A command, query or factory carries more than one HTTP verb annotation ('@get'/'@post'/'@put'/'@delete'/'@patch').", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [EmptyAuthRole] = D(EmptyAuthRole, "A command's, query's or factory's '@auth' names no role, or a blank one.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [DuplicateApiRoute] = D(DuplicateApiRoute, "Two declarations (command, query or factory) in one context resolve to the same HTTP route AND verb; the openapi document would carry a duplicate mapping key and the api layer would map two ambiguous endpoints.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [DuplicateApiAnnotation] = D(DuplicateApiAnnotation, "A command, query or factory repeats a single-valued API annotation ('@route' or '@auth'); only the last would take effect.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [VerbAnnotationArgument] = D(VerbAnnotationArgument, "An HTTP verb annotation ('@get'/'@post'/'@put'/'@delete'/'@patch') was given an argument; a verb is a bare marker and the argument would be discarded.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [VersionAnnotationOnCommand] = D(VersionAnnotationOnCommand, "A command or factory carries a '@since'/'@deprecated' evolution annotation; those apply to type declarations, and neither is one, so it would be discarded.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Error),
            [UnboundRouteToken] = D(UnboundRouteToken, "A '@route' template names a '{token}' that binds to nothing: no parameter/criterion of the declaration is named after it, and (for a command) it is not 'id' either. A query and a factory have no identity fallback at all.", DiagnosticCategory.Cqrs, DiagnosticSeverity.Warning),

            // ---- Multi-file, imports, modules --------------------------------
            [UnknownContext] = D(UnknownContext, "An import or qualified reference names a context that is not declared.", DiagnosticCategory.MultiFile, DiagnosticSeverity.Error),
            [NotExported] = D(NotExported, "An import or qualified reference names a type the target context does not declare.", DiagnosticCategory.MultiFile, DiagnosticSeverity.Error),
            [UnimportedReference] = D(UnimportedReference, "A type owned by another context is referenced without importing or qualifying it.", DiagnosticCategory.MultiFile, DiagnosticSeverity.Error),
            [AmbiguousReference] = D(AmbiguousReference, "An unqualified name is declared in more than one available context; qualify it.", DiagnosticCategory.MultiFile, DiagnosticSeverity.Error),
            [ModuleNameCollision] = D(ModuleNameCollision, "A module shares its name with a type in the same context.", DiagnosticCategory.MultiFile, DiagnosticSeverity.Error),

            // ---- Context maps, shared kernel, ACL, integration events --------
            [ContextMapUnknownContext] = D(ContextMapUnknownContext, "A context-map relation names a context that is not declared.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [DuplicateContextRelation] = D(DuplicateContextRelation, "Two relations are declared for the same pair of contexts.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [SelfRelation] = D(SelfRelation, "A context-map relation relates a context to itself.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [AclDirectUpstreamReference] = D(AclDirectUpstreamReference, "An anti-corruption-layer downstream references an upstream type directly instead of via a translated local type.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Warning),
            [SharedTypesOnNonKernel] = D(SharedTypesOnNonKernel, "A 'shared-kernel { }' block appears on a relation whose role is not shared-kernel.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [UnknownSharedKernelType] = D(UnknownSharedKernelType, "A shared-kernel type is declared by neither partner context of the relation.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [AclOnNonAclRole] = D(AclOnNonAclRole, "An 'acl { }' block appears on a relation whose role is not anti-corruption-layer.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [AclMappingType] = D(AclMappingType, "An ACL mapping references a context/type that does not match the relation's partners or does not exist.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [IntegrationEventLeaksInternals] = D(IntegrationEventLeaksInternals, "An integration-event field type references an internal type (entity, value, aggregate, domain event, read model, query).", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [UnknownPublishedEvent] = D(UnknownPublishedEvent, "A 'publishes' declaration names something that is not a locally declared integration event.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [DuplicatePublish] = D(DuplicatePublish, "A context publishes the same integration event more than once.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [SubscribeUnknownContext] = D(SubscribeUnknownContext, "A 'subscribes' declaration names a context that is not declared.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [SubscribeNotPublished] = D(SubscribeNotPublished, "A 'subscribes' declaration names an event the target context does not publish.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [SubscribeNoRelation] = D(SubscribeNoRelation, "A subscribe is not authorized by any open-host, published-language, or customer-supplier relation.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [DuplicateSubscribe] = D(DuplicateSubscribe, "A context subscribes to the same event more than once.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [SharedKernelTypeConflict] = D(SharedKernelTypeConflict, "A type is declared as shared by more than one shared-kernel relation.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [SubscribeHandlerNameCollision] = D(SubscribeHandlerNameCollision, "A context subscribes to two integration events with the same name from different publishers.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [SharedKernelNotShareable] = D(SharedKernelNotShareable, "A shared-kernel type is an entity or aggregate; only value objects and enums may be shared.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [AmbiguousMultiOwnerReference] = D(AmbiguousMultiOwnerReference, "A type declared in more than one context is referenced from a third; the flat-module emitters qualify it to a deterministic canonical owner.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Warning),
            [PublishUnknownIntegrationEvent] = D(PublishUnknownIntegrationEvent, "A 'publish' clause names something that is not an integration event of the enclosing context.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [PublishNotDeclared] = D(PublishNotDeclared, "A 'publish' clause names an integration event the enclosing context does not declare with 'publishes'.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),
            [PublishOutsideRoot] = D(PublishOutsideRoot, "Integration events may only be published from an aggregate root; neither an inner entity nor a standalone entity may publish.", DiagnosticCategory.ContextMaps, DiagnosticSeverity.Error),

            // ---- Model versioning & evolution --------------------------------
            [AnnotationVersionAboveContext] = D(AnnotationVersionAboveContext, "A @since annotation names a version higher than the context's declared version.", DiagnosticCategory.Versioning, DiagnosticSeverity.Warning),
            [PublishedTypeRemoved] = D(PublishedTypeRemoved, "A published type (integration event, shared-kernel, or open-host) present in the baseline was removed.", DiagnosticCategory.Versioning, DiagnosticSeverity.Error),
            [PublishedFieldRemoved] = D(PublishedFieldRemoved, "A field of a published type present in the baseline was removed.", DiagnosticCategory.Versioning, DiagnosticSeverity.Error),
            [PublishedFieldTypeChanged] = D(PublishedFieldTypeChanged, "A published field's type changed incompatibly from the baseline.", DiagnosticCategory.Versioning, DiagnosticSeverity.Error),
            [PublishedFieldNowRequired] = D(PublishedFieldNowRequired, "A published field that was optional in the baseline is now required.", DiagnosticCategory.Versioning, DiagnosticSeverity.Error),
            [PublishedRequiredFieldAdded] = D(PublishedRequiredFieldAdded, "A required field was added to a published type that exists in the baseline.", DiagnosticCategory.Versioning, DiagnosticSeverity.Error),
            [PublishedMemberRenamed] = D(PublishedMemberRenamed, "A published field was renamed (a same-shape field removed and re-added under a new name).", DiagnosticCategory.Versioning, DiagnosticSeverity.Error),
            [PublishedEnumMemberRemoved] = D(PublishedEnumMemberRemoved, "A value was removed from a published enum.", DiagnosticCategory.Versioning, DiagnosticSeverity.Error),
            [PublishedEventShapeChanged] = D(PublishedEventShapeChanged, "A published integration event's payload shape changed (a field added, removed, or retyped).", DiagnosticCategory.Versioning, DiagnosticSeverity.Error),

            // ---- DDD reference discipline ------------------------------------
            [ValueObjectReferencesEntity] = D(ValueObjectReferencesEntity, "A value-object field references an entity, aggregate, or other reference type; a value object has no identity and must be composed only of primitives, enums, ID value objects, and other value objects.", DiagnosticCategory.References, DiagnosticSeverity.Error),
            [EntityReferencesForeignAggregate] = D(EntityReferencesForeignAggregate, "An entity or aggregate field references another aggregate (or an entity in another aggregate) directly instead of by its identity.", DiagnosticCategory.References, DiagnosticSeverity.Error),
            [CommandParameterReferencesEntity] = D(CommandParameterReferencesEntity, "A command or factory parameter is an entity or aggregate; commands carry data and identities, not entity references.", DiagnosticCategory.References, DiagnosticSeverity.Error),
            [DomainEventReferencesEntity] = D(DomainEventReferencesEntity, "A domain-event field references an entity or aggregate; events carry data and identities, not entity references.", DiagnosticCategory.References, DiagnosticSeverity.Error),
            [EntityFieldReferencesMessageType] = D(EntityFieldReferencesMessageType, "An entity or aggregate-root field is typed as a domain/integration event, read model, or query; an entity holds domain state (value objects, enums, ids, child entities), not events, read models, or queries.", DiagnosticCategory.References, DiagnosticSeverity.Error),

            // ---- Constant-foldable default/derived expressions ---------------
            [DivisionByZeroInConstantDefault] = D(DivisionByZeroInConstantDefault, "A member's initializer — a stored constant default or a derived (computed) expression — divides by a provably-literal zero; no target can represent the result.", DiagnosticCategory.Expressions, DiagnosticSeverity.Error),

            // ---- Target capabilities -----------------------------------------
            [ConstructUnsupportedByTarget] = D(ConstructUnsupportedByTarget, "The model uses a construct (or the build requests an option) that the chosen target cannot emit yet, so it is left out of the generated code; promote it to an error with --strict-target or diagnostics.KOI1701 = error.", DiagnosticCategory.Targets, DiagnosticSeverity.Warning),

            // ---- Extension manifests -----------------------------------------
            [ExtensionIdMismatch] = D(ExtensionIdMismatch, "An extension manifest's 'id' is not lowercase kebab-case (^[a-z0-9][a-z0-9-]*$) or does not equal the extension's folder name.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionVersionNotSemver] = D(ExtensionVersionNotSemver, "An extension manifest's 'version' or 'apiVersion' is not a valid semantic version.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionPathEscapes] = D(ExtensionPathEscapes, "A contribution 'path' does not resolve inside the extension folder (traversal, an absolute path, or a symlink out).", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionUnknownCommand] = D(ExtensionUnknownCommand, "A command contribution's 'runs' names no existing command; a declarative command can only run a built-in command with arguments.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionSettingNotNamespaced] = D(ExtensionSettingNotNamespaced, "A setting contribution's 'key' is not prefixed with the extension id and a dot.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionUnsupportedContribution] = D(ExtensionUnsupportedContribution, "A 'contributes' key is not a declarative contribution kind: either reserved for executable extensions, which are not supported yet, or unknown.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionDuplicateContribution] = D(ExtensionDuplicateContribution, "Two contributions of the same kind in one manifest share an id (or a setting key).", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionUnknownCapability] = D(ExtensionUnknownCapability, "A declared capability's 'kind' is not one of fs:read, fs:write, net:fetch, process:exec, settings:write.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionManifestMalformed] = D(ExtensionManifestMalformed, "An extension folder's koine-extension.json is missing, unreadable, not valid JSON, or lacks a required field.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionInvalidValue] = D(ExtensionInvalidValue, "A manifest value breaks the published schema: a blank required string, a contribution id that is not kebab-case, a setting type or export format outside its enum, a severity rule that is not KOIxxxx → none|hidden|info|warning|error, or an 'args'/'options' that is not an object.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionPathMissing] = D(ExtensionPathMissing, "A contribution 'path' stays inside the extension folder but names nothing there (or a template folder lacks its template.json).", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionEmitTargetCollision] = D(ExtensionEmitTargetCollision, "An emitTargets contribution's 'target' is already served by a built-in emit target or by another template pack; a pack can add a target but never replace one.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [TemplatePackTemplateError] = D(TemplatePackTemplateError, "A template-pack template failed to parse or render: a syntax error, an unknown name, filter or partial, or a value used the wrong way. The message names the template and line.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [TemplatePackOutputPathEscapes] = D(TemplatePackOutputPathEscapes, "A template pack's layout rendered an output path that is absolute, climbs with '..', or has no folder, so it would not land inside the emit output directory.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionCapabilityInvalidScope] = D(ExtensionCapabilityInvalidScope, "A declared capability does not name what it reaches: its scope is missing or empty, it carries a field that belongs to another kind, or a scope is a wildcard such as * or ** (a grant can never mean everything).", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
            [ExtensionApiVersionUnsupported] = D(ExtensionApiVersionUnsupported, "An extension targets an extension-API version outside what this Koine supports: newer than its ceiling (the extension requires a newer Koine) or older than the never-raised floor.", DiagnosticCategory.Extensions, DiagnosticSeverity.Error),
        };
}
