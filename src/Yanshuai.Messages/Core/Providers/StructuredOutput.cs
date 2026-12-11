using System;
using Newtonsoft.Json.Linq;

namespace Yanshuai.Messages.Core
{
    public static class StructuredOutput
    {
        public const string ToolName = "structured_output";
        public const string ProbeSchemaJson = "{\"type\":\"object\",\"properties\":{\"ok\":{\"type\":\"boolean\"}},\"required\":[\"ok\"],\"additionalProperties\":false}";

        public static JObject ParseSchema(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) throw new ArgumentException("结构化输出 Schema 为空。");
            var schema = JObject.Parse(json);
            if ((string)schema["type"] != "object") throw new ArgumentException("结构化输出 Schema 顶层必须是 object。");
            return schema;
        }

        /// <summary>Gemini 使用 OpenAPI Schema 子集，类型名大写且不支持 additionalProperties。</summary>
        public static JToken ToGeminiSchema(JToken token)
        {
            var obj = token as JObject;
            if (obj == null) return token.DeepClone();
            var result = new JObject();
            foreach (var property in obj.Properties())
            {
                if (property.Name == "$schema" || property.Name == "additionalProperties") continue;
                if (property.Name == "type" && property.Value.Type == JTokenType.String)
                    result[property.Name] = ((string)property.Value).ToUpperInvariant();
                else if (property.Name == "properties" && property.Value is JObject)
                {
                    var properties = new JObject();
                    foreach (var child in ((JObject)property.Value).Properties())
                        properties[child.Name] = ToGeminiSchema(child.Value);
                    result[property.Name] = properties;
                }
                else if (property.Name == "items" || property.Name == "oneOf" || property.Name == "anyOf" || property.Name == "allOf")
                    result[property.Name] = ToGeminiSchema(property.Value);
                else
                    result[property.Name] = property.Value.DeepClone();
            }
            return result;
        }
    }
}
