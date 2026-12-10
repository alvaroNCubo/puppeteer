using Puppeteer.EventSourcing.Interpreter.Libraries;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;

namespace Puppeteer.EventSourcing.Follower
{
	// Represents a domain type left unresolved during parsing.
	// Used as a placeholder until the matching phase, where the real types are resolved.
	internal class UnresolvedDomainType : Type
	{
		private readonly string typeName;

		internal UnresolvedDomainType(string typeName)
		{
			ArgumentNullException.ThrowIfNull(typeName);

			this.typeName = typeName;
		}

		internal string TypeName => typeName;

		public override string Name => typeName;
		public override string FullName => typeName;
		public override string Namespace => null;
		public override Type BaseType => typeof(object);
		public override Type UnderlyingSystemType => this;
		public override Assembly Assembly => throw new NotSupportedException("UnresolvedDomainType has no associated Assembly until the matching phase");
		public override Guid GUID => throw new NotSupportedException();
		public override Module Module => throw new NotSupportedException();
		public override string AssemblyQualifiedName => throw new NotSupportedException();

		protected override TypeAttributes GetAttributeFlagsImpl() => TypeAttributes.Public;
		protected override ConstructorInfo GetConstructorImpl(BindingFlags bindingAttr, Binder binder, CallingConventions callConvention, Type[] types, ParameterModifier[] modifiers) => throw new NotSupportedException();
		public override ConstructorInfo[] GetConstructors(BindingFlags bindingAttr) => throw new NotSupportedException();
		public override Type GetElementType() => throw new NotSupportedException();
		public override EventInfo GetEvent(string name, BindingFlags bindingAttr) => throw new NotSupportedException();
		public override EventInfo[] GetEvents(BindingFlags bindingAttr) => throw new NotSupportedException();
		public override FieldInfo GetField(string name, BindingFlags bindingAttr) => throw new NotSupportedException();
		public override FieldInfo[] GetFields(BindingFlags bindingAttr) => throw new NotSupportedException();
		public override Type GetInterface(string name, bool ignoreCase) => throw new NotSupportedException();
		public override Type[] GetInterfaces() => throw new NotSupportedException();
		public override MemberInfo[] GetMembers(BindingFlags bindingAttr) => throw new NotSupportedException();
		protected override MethodInfo GetMethodImpl(string name, BindingFlags bindingAttr, Binder binder, CallingConventions callConvention, Type[] types, ParameterModifier[] modifiers) => throw new NotSupportedException();
		public override MethodInfo[] GetMethods(BindingFlags bindingAttr) => throw new NotSupportedException();
		public override Type GetNestedType(string name, BindingFlags bindingAttr) => throw new NotSupportedException();
		public override Type[] GetNestedTypes(BindingFlags bindingAttr) => throw new NotSupportedException();
		public override PropertyInfo[] GetProperties(BindingFlags bindingAttr) => throw new NotSupportedException();
		protected override PropertyInfo GetPropertyImpl(string name, BindingFlags bindingAttr, Binder binder, Type returnType, Type[] types, ParameterModifier[] modifiers) => throw new NotSupportedException();
		protected override bool HasElementTypeImpl() => false;
		protected override bool IsArrayImpl() => false;
		protected override bool IsByRefImpl() => false;
		protected override bool IsCOMObjectImpl() => false;
		protected override bool IsPointerImpl() => false;
		protected override bool IsPrimitiveImpl() => false;
		public override object InvokeMember(string name, BindingFlags invokeAttr, Binder binder, object target, object[] args, ParameterModifier[] modifiers, System.Globalization.CultureInfo culture, string[] namedParameters) => throw new NotSupportedException();
		public override object[] GetCustomAttributes(bool inherit) => throw new NotSupportedException();
		public override object[] GetCustomAttributes(Type attributeType, bool inherit) => throw new NotSupportedException();
		public override bool IsDefined(Type attributeType, bool inherit) => throw new NotSupportedException();
	}

	// Placeholder for an unresolved array type over a domain type (e.g. MyClass[]).
	// Mirror of UnresolvedDomainType, but for arrays.
	internal class UnresolvedArrayType : Type
	{
		private readonly Type elementType;

		internal UnresolvedArrayType(Type elementType)
		{
			ArgumentNullException.ThrowIfNull(elementType);
			this.elementType = elementType;
		}

		internal Type ElementType => elementType;

		public override string Name => $"{elementType.Name}[]";
		public override string FullName => $"{elementType.FullName}[]";
		public override string Namespace => elementType.Namespace;
		public override Type BaseType => typeof(Array);
		public override Type UnderlyingSystemType => this;
		public override Assembly Assembly => throw new NotSupportedException("UnresolvedArrayType has no associated Assembly until the matching phase");
		public override Guid GUID => throw new NotSupportedException();
		public override Module Module => throw new NotSupportedException();
		public override string AssemblyQualifiedName => throw new NotSupportedException();

		protected override TypeAttributes GetAttributeFlagsImpl() => TypeAttributes.Public;
		protected override ConstructorInfo GetConstructorImpl(BindingFlags bindingAttr, Binder binder, CallingConventions callConvention, Type[] types, ParameterModifier[] modifiers) => throw new NotSupportedException();
		public override ConstructorInfo[] GetConstructors(BindingFlags bindingAttr) => throw new NotSupportedException();

		// IMPORTANT: IsArrayImpl returns true to indicate this is an array.
		protected override bool IsArrayImpl() => true;

		// GetElementType returns the array's element type.
		public override Type GetElementType() => elementType;

		protected override bool HasElementTypeImpl() => true;

		public override EventInfo GetEvent(string name, BindingFlags bindingAttr) => throw new NotSupportedException();
		public override EventInfo[] GetEvents(BindingFlags bindingAttr) => throw new NotSupportedException();
		public override FieldInfo GetField(string name, BindingFlags bindingAttr) => throw new NotSupportedException();
		public override FieldInfo[] GetFields(BindingFlags bindingAttr) => throw new NotSupportedException();
		public override Type GetInterface(string name, bool ignoreCase) => throw new NotSupportedException();
		public override Type[] GetInterfaces() => throw new NotSupportedException();
		public override MemberInfo[] GetMembers(BindingFlags bindingAttr) => throw new NotSupportedException();
		protected override MethodInfo GetMethodImpl(string name, BindingFlags bindingAttr, Binder binder, CallingConventions callConvention, Type[] types, ParameterModifier[] modifiers) => throw new NotSupportedException();
		public override MethodInfo[] GetMethods(BindingFlags bindingAttr) => throw new NotSupportedException();
		public override Type GetNestedType(string name, BindingFlags bindingAttr) => throw new NotSupportedException();
		public override Type[] GetNestedTypes(BindingFlags bindingAttr) => throw new NotSupportedException();
		public override PropertyInfo[] GetProperties(BindingFlags bindingAttr) => throw new NotSupportedException();
		protected override PropertyInfo GetPropertyImpl(string name, BindingFlags bindingAttr, Binder binder, Type returnType, Type[] types, ParameterModifier[] modifiers) => throw new NotSupportedException();
		protected override bool IsByRefImpl() => false;
		protected override bool IsCOMObjectImpl() => false;
		protected override bool IsPointerImpl() => false;
		protected override bool IsPrimitiveImpl() => false;
		public override object InvokeMember(string name, BindingFlags invokeAttr, Binder binder, object target, object[] args, ParameterModifier[] modifiers, System.Globalization.CultureInfo culture, string[] namedParameters) => throw new NotSupportedException();
		public override object[] GetCustomAttributes(bool inherit) => throw new NotSupportedException();
		public override object[] GetCustomAttributes(Type attributeType, bool inherit) => throw new NotSupportedException();
		public override bool IsDefined(Type attributeType, bool inherit) => throw new NotSupportedException();
	}

	// Base node for all patterns.
	internal abstract class PatternNode
	{
	}

	internal class TypedValuePlaceholder
	{
		internal Type ValueType { get; }
		internal string VariableName { get; }

		// True when the source identifier is a DECLARED PARAMETER of the observed action
		// (its name is in the action's parameter signature) whose value simply did not
		// resolve at this moment — as opposed to a genuine global/local VARIABLE. The
		// distinction drives the capture contract: a $-capture over a declared parameter is
		// a legitimate (capturable) position whose value is transiently absent → graceful
		// no-match; a $-capture over a variable is an authoring error → hard
		// PatternCaptureException. Without this flag the two are indistinguishable once the
		// argument is reduced to a name-carrying placeholder.
		internal bool IsDeclaredParameter { get; }

		// True when the source identifier is a local of the script (a `var` or a loop variable).
		internal bool IsLocal { get; }

		internal TypedValuePlaceholder(Type valueType, string variableName = null, bool isDeclaredParameter = false, bool isLocal = false)
		{
			ArgumentNullException.ThrowIfNull(valueType);
			IsLocal = isLocal;
			ValueType = valueType;
			VariableName = variableName;
			IsDeclaredParameter = isDeclaredParameter;
		}
	}

	internal class OutParameterMarker
	{
		internal Type ValueType { get; }
		internal string ParameterName { get; }

		internal OutParameterMarker(Type valueType, string parameterName)
		{
			ArgumentNullException.ThrowIfNull(valueType);
			ArgumentNullException.ThrowIfNull(parameterName);
			ValueType = valueType;
			ParameterName = parameterName;
		}
	}

	// Root pattern that contains a list of expressions.
	internal class PatternListNode : PatternNode
	{
		internal List<ExpressionNode> Expressions { get; }

		// Script information captured for matching.
		private List<ScriptLiteral> scriptLiterals = new List<ScriptLiteral>();
		private List<ScriptIdentifier> scriptIdentifiers = new List<ScriptIdentifier>();
		private List<ScriptMemberAccess> scriptMemberAccesses = new List<ScriptMemberAccess>();
		private List<ScriptChainedAccess> scriptChainedAccesses = new List<ScriptChainedAccess>();
		private List<ScriptConstructorCall> scriptConstructorCalls = new List<ScriptConstructorCall>();
		private List<ScriptMethodCall> scriptMethodCalls = new List<ScriptMethodCall>();
		private List<ScriptAssignment> scriptAssignments = new List<ScriptAssignment>();

		// Plan 7 of the Tell primitive roadmap: tell-shaped journal entries the
		// matcher will compare against TellPatternNode / DeliveredPatternNode.
		// Saga tells are intentionally NOT registered — saga matchers come with
		// Plan 8 of the roadmap.
		private List<ScriptTellStatement> scriptTellStatements = new List<ScriptTellStatement>();
		private List<ScriptDeliveredStatement> scriptDeliveredStatements = new List<ScriptDeliveredStatement>();
		private List<ScriptUndeliveredStatement> scriptUndeliveredStatements = new List<ScriptUndeliveredStatement>();

		internal PatternListNode(List<ExpressionNode> expressions)
		{
			ArgumentNullException.ThrowIfNull(expressions);

			Expressions = expressions;
		}

		// The free identifiers of this pattern that the Reaction also uses in another Seek.
		// Another Seek matches another script, and only a slot of puppet memory is the same
		// storage in two scripts, so these names bind only names of puppet memory: a local of
		// one script never correlates with a name of another script. Set by the Reaction as
		// its Seeks are declared.
		private IReadOnlySet<string> memoryOnlyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		internal IReadOnlySet<string> MemoryOnlyNames
		{
			get => memoryOnlyNames;
			set
			{
				ArgumentNullException.ThrowIfNull(value);
				memoryOnlyNames = value;
			}
		}

		// Convenience methods used by Program to populate script information.
		internal void RegisterLiteral(object value, Type type, int position)
		{
			ArgumentNullException.ThrowIfNull(type);

			scriptLiterals.Add(new ScriptLiteral(value, type, position));
		}
		internal void RegisterIdentifier(string name, Type resolvedType, int position)
		{
			ArgumentNullException.ThrowIfNull(name);
			ArgumentNullException.ThrowIfNull(resolvedType);

			scriptIdentifiers.Add(new ScriptIdentifier(name, resolvedType, position));
		}

		internal void RegisterParameterIdentifier(string name, Type resolvedType, int position, Parameter parameterRef)
		{
			ArgumentNullException.ThrowIfNull(name);
			ArgumentNullException.ThrowIfNull(resolvedType);
			ArgumentNullException.ThrowIfNull(parameterRef);

			scriptIdentifiers.Add(new ScriptParameterIdentifier(name, resolvedType, position, parameterRef));
		}
		internal void RegisterMemberAccess(string targetName, string memberName, MemberInfo member, int position, Type receiverType = null, bool targetIsLocal = false)
		{
			ArgumentNullException.ThrowIfNull(memberName);
			ArgumentNullException.ThrowIfNull(member);

			scriptMemberAccesses.Add(new ScriptMemberAccess(targetName, memberName, member, position, receiverType, targetIsLocal));
		}
		internal void RegisterChainedAccess(List<MemberInfo> chain, int position)
		{
			ArgumentNullException.ThrowIfNull(chain);
			if (chain.Count == 0) throw new ArgumentException("The chain cannot be empty.", nameof(chain));

			scriptChainedAccesses.Add(new ScriptChainedAccess(chain, position));
		}
		internal void RegisterConstructorCall(Type type, List<Type> arguments, ConstructorInfo constructor, List<object> argumentValues, int position)
		{
			ArgumentNullException.ThrowIfNull(type);
			ArgumentNullException.ThrowIfNull(arguments);

			scriptConstructorCalls.Add(new ScriptConstructorCall(type, arguments, constructor, argumentValues ?? new List<object>(), position));
		}
		internal void RegisterMethodCall(MethodInfo method, object target, List<object> arguments, int position, string targetName = null, Type receiverType = null, bool targetIsLocal = false)
		{
			ArgumentNullException.ThrowIfNull(method);

			scriptMethodCalls.Add(new ScriptMethodCall(method, target, arguments ?? new List<object>(), position, targetName, receiverType, targetIsLocal));
		}
		internal void RegisterAssignment(string targetName, Type targetType, object value, int position, bool targetIsLocal = false, bool isKeepDeclaration = false)
		{
			ArgumentNullException.ThrowIfNull(targetName);
			ArgumentNullException.ThrowIfNull(targetType);

			scriptAssignments.Add(new ScriptAssignment(targetName, targetType, value, position, targetIsLocal, isKeepDeclaration));
		}

		// Register an outbound tell sentence from the script's parsed AST so the
		// matcher can compare it against TellPatternNode entries in the Reaction's
		// pattern.
		internal void RegisterTellStatement(string messageName, string addressee, object addresseeInstanceValue, object[] withValues, string envelopeId, int position)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(messageName);
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);
			ArgumentNullException.ThrowIfNull(withValues);

			scriptTellStatements.Add(new ScriptTellStatement(messageName, addressee, addresseeInstanceValue, withValues, envelopeId, position));
		}

		internal void RegisterDeliveredStatement(string ackId, string fromAddressee, object fromAddresseeInstanceValue, int position)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(ackId);
			ArgumentException.ThrowIfNullOrWhiteSpace(fromAddressee);

			scriptDeliveredStatements.Add(new ScriptDeliveredStatement(ackId, fromAddressee, fromAddresseeInstanceValue, position));
		}

		internal void RegisterUndeliveredStatement(string envelopeId, string addressee, int position)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);

			scriptUndeliveredStatements.Add(new ScriptUndeliveredStatement(envelopeId, addressee, position));
		}

		// Accessors for the matching.
		internal IReadOnlyList<ScriptLiteral> ScriptLiterals => scriptLiterals;
		internal IReadOnlyList<ScriptIdentifier> ScriptIdentifiers => scriptIdentifiers;
		internal IReadOnlyList<ScriptMemberAccess> ScriptMemberAccesses => scriptMemberAccesses;
		internal IReadOnlyList<ScriptChainedAccess> ScriptChainedAccesses => scriptChainedAccesses;
		internal IReadOnlyList<ScriptConstructorCall> ScriptConstructorCalls => scriptConstructorCalls;
		internal IReadOnlyList<ScriptMethodCall> ScriptMethodCalls => scriptMethodCalls;
		internal IReadOnlyList<ScriptAssignment> ScriptAssignments => scriptAssignments;
		internal IReadOnlyList<ScriptTellStatement> ScriptTellStatements => scriptTellStatements;
		internal IReadOnlyList<ScriptDeliveredStatement> ScriptDeliveredStatements => scriptDeliveredStatements;
		internal IReadOnlyList<ScriptUndeliveredStatement> ScriptUndeliveredStatements => scriptUndeliveredStatements;
		internal void ClearScriptInfo()
		{
			scriptLiterals.Clear();
			scriptIdentifiers.Clear();
			scriptMemberAccesses.Clear();
			scriptChainedAccesses.Clear();
			scriptConstructorCalls.Clear();
			scriptMethodCalls.Clear();
			scriptAssignments.Clear();
			scriptTellStatements.Clear();
			scriptDeliveredStatements.Clear();
			scriptUndeliveredStatements.Clear();
		}
	}

	// Structures that hold script information captured for matching.

	internal class ScriptLiteral
	{
		internal object Value { get; }
		internal Type Type { get; }
		internal int Position { get; }

		internal ScriptLiteral(object value, Type type, int position)
		{
			Type = type;
			Value = value;
			Position = position;
		}
	}

	internal class ScriptIdentifier
	{
		internal string Name { get; }
		internal Type ResolvedType { get; }
		internal int Position { get; }

		internal ScriptIdentifier(string name, Type resolvedType, int position)
		{
			Name = name;
			ResolvedType = resolvedType;
			Position = position;
		}
	}

	internal class ScriptParameterIdentifier : ScriptIdentifier
	{
		internal Parameter ParameterRef { get; }

		internal ScriptParameterIdentifier(string name, Type resolvedType, int position, Parameter parameterRef)
			: base(name, resolvedType, position)
		{
			ArgumentNullException.ThrowIfNull(parameterRef);
			ParameterRef = parameterRef;
		}
	}

	internal class ScriptMemberAccess
	{
		internal string TargetName { get; }
		internal string MemberName { get; }
		internal MemberInfo Member { get; }
		internal int Position { get; }
		// Static type of the receiver as the script typed it (may be a subtype of the
		// member's DeclaringType when the member is inherited from an abstract base). Lets
		// the matcher accept a receiver-type pattern written against the declared type, not
		// only against the type that declares the member. Null when the receiver is an
		// unnamed chained expression whose type was not resolved.
		internal Type ReceiverType { get; }

		// True when the receiver is a local of the script (a `var` or a loop variable).
		internal bool TargetIsLocal { get; }

		internal ScriptMemberAccess(string targetName, string memberName, MemberInfo member, int position, Type receiverType = null, bool targetIsLocal = false)
		{
			TargetIsLocal = targetIsLocal;
			TargetName = targetName;
			MemberName = memberName;
			Member = member;
			Position = position;
			ReceiverType = receiverType;
		}
	}

	internal class ScriptChainedAccess
	{
		internal List<MemberInfo> Chain { get; }
		internal int Position { get; }

		internal ScriptChainedAccess(List<MemberInfo> chain, int position)
		{
			Chain = chain;
			Position = position;
		}
	}

	internal class ScriptConstructorCall
	{
		internal Type Type { get; }
		internal List<Type> Arguments { get; }
		// Resolved constructor overload (its GetParameters gives the declared signature — the
		// source of truth for ':T' overload selection, same role as ScriptMethodCall.Method).
		internal ConstructorInfo Constructor { get; }
		// Observed invocation argument VALUES (parallel to ScriptMethodCall.Arguments), so a
		// constructor position can capture/constrain/compare $x like a method argument.
		internal List<object> ArgumentValues { get; }
		internal int Position { get; }

		internal ScriptConstructorCall(Type type, List<Type> arguments, ConstructorInfo constructor, List<object> argumentValues, int position)
		{
			Type = type;
			Arguments = arguments;
			Constructor = constructor;
			ArgumentValues = argumentValues;
			Position = position;
		}
	}

	internal class ScriptMethodCall
	{
		internal MethodInfo Method { get; }
		internal object Target { get; }
		internal List<object> Arguments { get; }
		internal int Position { get; }
		internal string TargetName { get; }
		// Static type of the receiver as the script typed it (may be a subtype of the
		// method's DeclaringType when the method is inherited from an abstract base). Lets
		// the matcher accept a receiver-type pattern written against the declared type, not
		// only against the type that declares the method. Null when the receiver is an
		// unnamed chained expression whose type was not resolved.
		internal Type ReceiverType { get; }

		// True when the receiver is a local of the script (a `var` or a loop variable).
		internal bool TargetIsLocal { get; }

		internal ScriptMethodCall(MethodInfo method, object target, List<object> arguments, int position, string targetName = null, Type receiverType = null, bool targetIsLocal = false)
		{
			TargetIsLocal = targetIsLocal;
			Method = method;
			Target = target;
			Arguments = arguments;
			Position = position;
			TargetName = targetName;
			ReceiverType = receiverType;
		}
	}

	// An outbound tell sentence captured from the script's parsed AST, resolved to
	// runtime values so the matcher can compare it against a TellPatternNode without
	// re-evaluating expressions.
	internal class ScriptTellStatement
	{
		internal string MessageName { get; }
		internal string Addressee { get; }
		internal object AddresseeInstanceValue { get; }   // null for a role-only tell
		internal object[] WithValues { get; }
		internal string EnvelopeId { get; }               // content hash hex or the `once` literal
		internal int Position { get; }

		internal ScriptTellStatement(string messageName, string addressee, object addresseeInstanceValue, object[] withValues, string envelopeId, int position)
		{
			MessageName = messageName;
			Addressee = addressee;
			AddresseeInstanceValue = addresseeInstanceValue;
			WithValues = withValues;
			EnvelopeId = envelopeId;
			Position = position;
		}
	}

	// An ack sentence captured from the script's parsed AST, ready for comparison
	// against a DeliveredPatternNode.
	// The script-side record of a non-delivery verdict, collected during
	// PreparePatternMatching so a Reaction can observe that an utterance did not
	// arrive. The origin writes this in its OWN journal, about its own experience:
	// the hearer is never in a position to say it.
	internal class ScriptUndeliveredStatement
	{
		internal string EnvelopeId { get; }
		internal string Addressee { get; }
		internal int Position { get; }

		internal ScriptUndeliveredStatement(string envelopeId, string addressee, int position)
		{
			EnvelopeId = envelopeId;
			Addressee = addressee;
			Position = position;
		}
	}

	internal class ScriptDeliveredStatement
	{
		internal string AckId { get; }
		internal string FromAddressee { get; }
		internal object FromAddresseeInstanceValue { get; }
		internal int Position { get; }

		internal ScriptDeliveredStatement(string ackId, string fromAddressee, object fromAddresseeInstanceValue, int position)
		{
			AckId = ackId;
			FromAddressee = fromAddressee;
			FromAddresseeInstanceValue = fromAddresseeInstanceValue;
			Position = position;
		}
	}

	internal class ScriptAssignment
	{
		internal string TargetName { get; }
		internal Type TargetType { get; }
		internal object Value { get; }
		internal int Position { get; }

		// True when the assignment writes a local of the script (a `var` or a loop variable).
		internal bool TargetIsLocal { get; }
		// True when the assignment is the `keep` that declares a slot of puppet memory.
		internal bool IsKeepDeclaration { get; }

		internal ScriptAssignment(string targetName, Type targetType, object value, int position, bool targetIsLocal = false, bool isKeepDeclaration = false)
		{
			ArgumentNullException.ThrowIfNull(targetName);
			ArgumentNullException.ThrowIfNull(targetType);
			if (targetIsLocal && isKeepDeclaration) throw new ArgumentException("A keep declaration writes puppet memory, not a local.", nameof(isKeepDeclaration));

			TargetIsLocal = targetIsLocal;
			IsKeepDeclaration = isKeepDeclaration;

			TargetName = targetName;
			TargetType = targetType;
			Value = value;
			Position = position;
		}
	}

	// Base node for expressions.
	internal abstract class ExpressionNode : PatternNode
	{
	}

	// Instance access: [instance:Type].Member
	internal class InstanceAccessNode : ExpressionNode
	{
		internal string InstanceName { get; }
		internal string TypeName { get; }
		internal MemberAccessNode MemberAccess { get; }

		internal InstanceAccessNode(string instanceName, string typeName, MemberAccessNode memberAccess)
		{
			ArgumentNullException.ThrowIfNull(typeName);

			InstanceName = instanceName; // may be null or "_"
			TypeName = typeName;
			MemberAccess = memberAccess; // may be null
		}
	}

	// Type access: [Type].Member
	internal class TypeAccessNode : ExpressionNode
	{
		internal string TypeName { get; }
		internal MemberAccessNode MemberAccess { get; }

		internal TypeAccessNode(string typeName, MemberAccessNode memberAccess)
		{
			ArgumentNullException.ThrowIfNull(typeName);

			TypeName = typeName;
			MemberAccess = memberAccess; // may be null
		}
	}

	// Constructor call: Class(...) or [Class](...)
	internal class ConstructorCallNode : ExpressionNode
	{
		internal string TypeName { get; }
		internal List<ParameterNode> Parameters { get; }

		internal ConstructorCallNode(string typeName, List<ParameterNode> parameters)
		{
			ArgumentNullException.ThrowIfNull(typeName);

			TypeName = typeName;
			Parameters = parameters ?? new List<ParameterNode>();
		}
	}

	// Assignment: $variable = expression;
	internal class AssignmentNode : ExpressionNode
	{
		internal string VariableName { get; }
		internal ExpressionNode Value { get; }
		// `keep o = ...;` in a pattern matches only the `keep` that declares the slot, not the
		// assignments that write it afterwards.
		internal bool IsKeep { get; }

		internal AssignmentNode(string variableName, ExpressionNode value, bool isKeep = false)
		{
			ArgumentNullException.ThrowIfNull(variableName);
			ArgumentNullException.ThrowIfNull(value);

			VariableName = variableName;
			Value = value;
			IsKeep = isKeep;
		}
	}

	// Partial pattern: ... pattern1 ... pattern2 ...
	// Represents a sequence of patterns with wildcards (...) before, after, or between them.
	internal class PartialPatternNode : ExpressionNode
	{
		internal bool HasLeadingWildcard { get; }  // True when ... precedes the first pattern.
		internal List<ExpressionNode> Patterns { get; }  // List of patterns.
		internal bool HasTrailingWildcard { get; }  // True when ... follows the last pattern.

		internal PartialPatternNode(bool hasLeadingWildcard, List<ExpressionNode> patterns, bool hasTrailingWildcard)
		{
			ArgumentNullException.ThrowIfNull(patterns);
			if (patterns.Count == 0)
				throw new ArgumentException("The list of patterns cannot be empty.", nameof(patterns));

			HasLeadingWildcard = hasLeadingWildcard;
			Patterns = patterns;
			HasTrailingWildcard = hasTrailingWildcard;
		}
	}

	internal class WildcardExpressionNode : ExpressionNode
	{
		internal WildcardExpressionNode()
		{
		}
	}

	internal class LiteralExpressionNode : ExpressionNode
	{
		internal LiteralParameterNode Literal { get; }

		internal LiteralExpressionNode(LiteralParameterNode literal)
		{
			ArgumentNullException.ThrowIfNull(literal);
			Literal = literal;
		}
	}

	// Member access (property or method).
	internal class MemberAccessNode : PatternNode
	{
		internal string MemberName { get; }
		internal List<ParameterNode> Parameters { get; } // null when this is not a method.
		internal MemberAccessNode NextAccess { get; } // used for chaining.

		internal MemberAccessNode(string memberName, List<ParameterNode> parameters, MemberAccessNode nextAccess)
		{
			ArgumentNullException.ThrowIfNull(memberName);

			MemberName = memberName;
			Parameters = parameters; // null for properties.
			NextAccess = nextAccess; // null when there is no chaining.
		}
	}

	// Base node for parameters.
	internal abstract class ParameterNode : PatternNode
	{
	}

	// Wildcard: _
	internal class WildcardParameterNode : ParameterNode
	{
	}

	// Variable: $identifier
	internal class VariableParameterNode : ParameterNode
	{
		internal string VariableName { get; }

		internal VariableParameterNode(string variableName)
		{
			ArgumentNullException.ThrowIfNull(variableName);

			VariableName = variableName;
		}
	}

	// Literal
	internal class LiteralParameterNode : ParameterNode
	{
		internal object Value { get; }
		internal Type LiteralType { get; }
		internal Type ExplicitType { get; } // Type specified explicitly with ':'.

		internal LiteralParameterNode(object value, Type literalType, Type explicitType = null)
		{
			ArgumentNullException.ThrowIfNull(literalType);

			Value = value;
			LiteralType = literalType;
			ExplicitType = explicitType;
		}

		internal bool CompareLiteralsUsingInterpreter(object scriptValue)
		{
			if (Value == null || scriptValue == null) return false;

			try
			{
				// Build AST literals for both values.
				AstExpression patternLiteral = CreateLiteralExpression(Value);
				AstExpression scriptLiteral = CreateLiteralExpression(scriptValue);

				// Build the equality operation.
				var opIgualQue = new OpEqual(patternLiteral, scriptLiteral);

				// Run the comparison through the interpreter's logic.
				var result = opIgualQue.Execute();

				return result is bool boolResult && boolResult;
			}
			catch
			{
				// On failure, fall back to direct comparison.
				return Value.Equals(scriptValue);
			}
		}

		private AstExpression CreateLiteralExpression(object value)
		{
			if (value == null)
				return new LiteralNull();

			Type valueType = value.GetType();

			if (valueType == typeof(int))
				return new LiteralNumber((int)value);

			if (valueType == typeof(double))
				return new LiteralDouble((double)value);

			if (valueType == typeof(decimal))
				return new LiteralDecimal((decimal)value);

			if (valueType == typeof(string))
				return new LiteralString((string)value);

			if (valueType == typeof(bool))
				return (bool)value ? LiteralBoolean.LiteralTrue : LiteralBoolean.LiteralFalse;

			if (valueType == typeof(DateTime))
				return new LiteralDateTime((DateTime)value);

			// Fallback for unrecognized types.
			throw new InvalidOperationException($"Cannot create a literal for type '{valueType.Name}'.");
		}
	}

	// Typed parameter (identifier with an explicit type).
	internal class TypedParameterNode : ParameterNode
	{
		internal string ParameterName { get; } // may be null when only ':Type' is given.
		internal Type ParameterType { get; }

		internal TypedParameterNode(string parameterName, Type parameterType)
		{
			ArgumentNullException.ThrowIfNull(parameterType);

			ParameterName = parameterName;
			ParameterType = parameterType;
		}
	}

	// Argument that is itself a call-with-receiver: foo([_:Derived].goo($x)).
	// Wraps the call's ExpressionNode (InstanceAccessNode / TypeAccessNode).
	// The matcher matches it against the registered ScriptMethodCalls (not against the
	// argument's placeholder value, which is unknown because matching is static):
	// "such a call-with-receiver exists", capturing its inner $vars. It does not verify
	// the exact result->argument binding (sugar over a flat obligation).
	internal class NestedCallParameterNode : ParameterNode
	{
		internal ExpressionNode Call { get; }

		internal NestedCallParameterNode(ExpressionNode call)
		{
			ArgumentNullException.ThrowIfNull(call);

			Call = call;
		}
	}

	// Operators supported by guard clauses.
	internal enum GuardOperator
	{
		Equal,           // ==
		NotEqual,        // !=
		GreaterThan,     // >
		LessThan,        // <
		GreaterOrEqual,  // >=
		LessOrEqual,     // <=
		Contains,        // contains 'literal'
		NotContains      // not contains 'literal'
	}

	// A single 'where' clause: $variable op literal | not contains 'literal' | contains 'literal'.
	internal class GuardClause
	{
		internal string VariableName { get; }    // Name of the captured variable (null for not contains / contains).
		internal GuardOperator Operator { get; }
		internal object Value { get; }           // Literal value to compare against.
		internal Type ValueType { get; }

		internal GuardClause(string variableName, GuardOperator op, object value, Type valueType)
		{
			ArgumentNullException.ThrowIfNull(value);
			ArgumentNullException.ThrowIfNull(valueType);

			VariableName = variableName; // May be null for contains/not contains over the whole script.
			Operator = op;
			Value = value;
			ValueType = valueType;
		}
	}

	// Wrapper that attaches guard clauses ('where') to any expression.
	internal class GuardedExpressionNode : ExpressionNode
	{
		internal ExpressionNode InnerExpression { get; }
		internal List<GuardClause> Guards { get; }

		internal GuardedExpressionNode(ExpressionNode innerExpression, List<GuardClause> guards)
		{
			ArgumentNullException.ThrowIfNull(innerExpression);
			ArgumentNullException.ThrowIfNull(guards);
			if (guards.Count == 0)
				throw new ArgumentException("The guard list cannot be empty.", nameof(guards));

			InnerExpression = innerExpression;
			Guards = guards;
		}
	}

	// One branch of an OR alternative, with an optional label.
	internal class AlternativeBranch
	{
		internal ExpressionNode Expression { get; }
		internal string Label { get; } // 'as' label; may be null.

		internal AlternativeBranch(ExpressionNode expression, string label)
		{
			ArgumentNullException.ThrowIfNull(expression);
			Expression = expression;
			Label = label;
		}
	}

	// OR alternative: pattern1 | pattern2 [as 'label'] | pattern3 [as 'label']
	internal class AlternativeExpressionNode : ExpressionNode
	{
		internal List<AlternativeBranch> Branches { get; }

		internal AlternativeExpressionNode(List<AlternativeBranch> branches)
		{
			ArgumentNullException.ThrowIfNull(branches);
			if (branches.Count < 2)
				throw new ArgumentException("An alternative must have at least 2 branches.", nameof(branches));

			Branches = branches;
		}
	}

	// Pattern node for outbound tell statements in the journal. The DSL pattern
	// syntax mirrors the assertive form:
	//
	//     tell <Message> [with <withParams>] to <Addressee>[(<instanceParam>)] [once <onceParam>]
	//
	// where each <param> can be a wildcard (_), a variable bind ($name), a literal,
	// or a typed variant.
	// The message name and the addressee are NAMES, so a bare word in either position
	// still means that word — the selectivity every pattern relies on. They are
	// ParameterNodes rather than strings so the position ALSO accepts $var and _: a
	// ThenSeek can then correlate the role it saw earlier instead of hardcoding one it
	// must know at authoring time. `tell Owed to $destino` -> `delivered $id to
	// $destino` is a correlation; `... from Loyalty` never was.
	internal class TellPatternNode : ExpressionNode
	{
		internal ParameterNode MessageName { get; }
		internal List<ParameterNode> WithParameters { get; }      // empty when the pattern omits `with`
		internal ParameterNode Addressee { get; }
		internal ParameterNode AddresseeInstanceParameter { get; } // null when the pattern omits (instance)
		internal ParameterNode OnceParameter { get; }             // null when the pattern omits `once`

		internal TellPatternNode(ParameterNode messageName, List<ParameterNode> withParameters, ParameterNode addressee, ParameterNode addresseeInstanceParameter, ParameterNode onceParameter)
		{
			ArgumentNullException.ThrowIfNull(messageName);
			ArgumentNullException.ThrowIfNull(withParameters);
			ArgumentNullException.ThrowIfNull(addressee);

			MessageName = messageName;
			WithParameters = withParameters;
			Addressee = addressee;
			AddresseeInstanceParameter = addresseeInstanceParameter;
			OnceParameter = onceParameter;
		}
	}

	// Pattern node for ack sentences in the journal. The DSL pattern syntax is:
	//
	//     delivered <idParam> [to <Addressee>[(<instanceParam>)]]
	//
	// where <ackIdParam> is typically a variable bind ($tid) so the Seek that
	// matched the originating tell can correlate against a ThenSeek. The `from`
	// clause is optional in the pattern — if present it filters by addressee.
	// `undelivered <idParam> [to <Addressee>]` -- observing that an utterance
	// did not arrive. It is the failure-side twin of the ack pattern, and the origin
	// matching it is matching its own verdict about its own utterance.
	internal class UndeliveredPatternNode : ExpressionNode
	{
		internal ParameterNode EnvelopeIdParameter { get; }
		internal ParameterNode Addressee { get; }   // null when the pattern omits `by <Addressee>`

		internal UndeliveredPatternNode(ParameterNode envelopeIdParameter, ParameterNode addressee)
		{
			ArgumentNullException.ThrowIfNull(envelopeIdParameter);

			EnvelopeIdParameter = envelopeIdParameter;
			Addressee = addressee;
		}
	}

	internal class DeliveredPatternNode : ExpressionNode
	{
		internal ParameterNode AckIdParameter { get; }
		internal ParameterNode FromAddressee { get; }                  // null when the pattern omits `from <Addressee>`
		internal ParameterNode FromAddresseeInstanceParameter { get; } // null when no instance is named

		internal DeliveredPatternNode(ParameterNode ackIdParameter, ParameterNode fromAddressee, ParameterNode fromAddresseeInstanceParameter)
		{
			ArgumentNullException.ThrowIfNull(ackIdParameter);
			if (fromAddressee == null && fromAddresseeInstanceParameter != null)
			{
				throw new ArgumentNullException(nameof(fromAddressee), "fromAddressee must be provided when fromAddresseeInstanceParameter is given.");
			}

			AckIdParameter = ackIdParameter;
			FromAddressee = fromAddressee;
			FromAddresseeInstanceParameter = fromAddresseeInstanceParameter;
		}
	}
}
