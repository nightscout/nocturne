namespace Nocturne.Infrastructure.Data.Common
{
    /// <summary>
    /// Unwraps the <c>ObjectId(...)</c> wrapper that older Nightscout data puts around an id.
    /// <see cref="Nocturne.Core.Models.MongoObjectId"/> checks whether a string is an ObjectId.
    /// </summary>
    public static class MongoIdUtils
    {
        /// <summary>
        /// Unwraps an ObjectId(...) wrapper format commonly found in older Nightscout data.
        /// Returns the bare 24-character hex string if wrapped, or the original value if not.
        /// </summary>
        /// <param name="id">The ID string, possibly wrapped as "ObjectId(hex24)"</param>
        /// <returns>The unwrapped ID, or the original value if not wrapped</returns>
        public static string? UnwrapObjectId(string? id)
        {
            if (string.IsNullOrEmpty(id))
                return id;

            if (id.StartsWith("ObjectId(", StringComparison.Ordinal) && id.EndsWith(')'))
            {
                return id.Substring(9, id.Length - 10);
            }

            return id;
        }
    }
}
