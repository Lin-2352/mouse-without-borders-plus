// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.PowerToys.Settings.UI.Library
{
    public abstract class BasePTModuleSettings
    {
        private static readonly JsonSerializerOptions _jsonSerializerOptions = new JsonSerializerOptions
        {
            IncludeFields = true,
        };

        [JsonPropertyName("name")]
        public string Name { get; set; }

        [JsonPropertyName("version")]
        public string Version { get; set; }

        public virtual string ToJsonString()
        {
            // Pass the runtime type so derived properties are serialized, not only the base class ones.
            return JsonSerializer.Serialize(this, GetType(), _jsonSerializerOptions);
        }

        public override int GetHashCode()
        {
            return ToJsonString().GetHashCode();
        }

        public override bool Equals(object obj)
        {
            var settings = obj as BasePTModuleSettings;
            return settings?.ToJsonString() == ToJsonString();
        }
    }
}
