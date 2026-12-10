using System;
using System.Reflection;

namespace Choreography.StageManager
{
    public static class StageManagerFactory
    {
        public static T Create<T>(PerformerId id, string actorName) where T : StageManager
        {
            if (string.IsNullOrWhiteSpace(actorName))
                throw new ArgumentNullException(nameof(actorName));

            if (typeof(T) == typeof(StageManagerV1))
                return (T)(StageManager)new StageManagerV1(id, actorName);

            if (typeof(T) == typeof(StageManagerV2))
                return (T)(StageManager)new StageManagerV2(id, actorName);

            throw new ArgumentException($"Unknown Stage type: {typeof(T).Name}");
        }

        public static T Create<T>(PerformerId id, string actorName, params Assembly[] libraryAssemblies)
            where T : StageManager
        {
            if (string.IsNullOrWhiteSpace(actorName))
                throw new ArgumentNullException(nameof(actorName));
            ArgumentNullException.ThrowIfNull(libraryAssemblies);

            if (typeof(T) == typeof(StageManagerV1))
                return (T)(StageManager)new StageManagerV1(id, actorName, libraryAssemblies);

            if (typeof(T) == typeof(StageManagerV2))
                return (T)(StageManager)new StageManagerV2(id, actorName, libraryAssemblies);

            throw new ArgumentException($"Unknown Stage type: {typeof(T).Name}");
        }
    }
}
