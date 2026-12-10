using System;

namespace Choreography.Theater
{
	// A Binding is the staging-side counterpart of a Role: it names one way a Performance
	// exteriorises what a role does (formatter, output target, authoring transpiler), and
	// like a role it is a type, so `Via<TBinding>()` is checked by the compiler.
	//
	// A Performance registers binding instances with Binds. The first time a staged
	// role goes Via<TBinding>(), the binding configures a face of the owning
	// Performance (the projection wrapper constructor), so every face shares the same
	// actor and journal and differs only in how it renders and where it pushes.
	public abstract class Binding
	{
		public string Name => GetType().Name;

		protected abstract void Configure(PerformanceV2 face);

		internal PerformanceV2 Realize(PerformanceV2 owner)
		{
			ArgumentNullException.ThrowIfNull(owner);

			PerformanceV2 face = new PerformanceV2(owner);
			Configure(face);
			return face;
		}
	}
}
