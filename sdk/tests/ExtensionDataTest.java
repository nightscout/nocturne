package org.nightscoutfoundation.nocturne;

import static org.junit.jupiter.api.Assertions.*;

import com.google.gson.Gson;
import com.google.gson.JsonArray;
import com.google.gson.JsonElement;
import com.google.gson.JsonObject;
import com.google.gson.JsonParser;
import com.google.gson.annotations.SerializedName;
import java.io.InputStreamReader;
import java.io.Reader;
import java.lang.reflect.Field;
import java.nio.charset.StandardCharsets;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.Objects;
import java.util.stream.Stream;
import org.junit.jupiter.api.DynamicTest;
import org.junit.jupiter.api.TestFactory;

/**
 * Reads and writes the filled objects of sdk/extension-data-samples.js with the SDK's own Gson: one for each model
 * that has extension data. Copied into the generated Java and Kotlin projects, each with a subclass that names its
 * Gson and its model package.
 */
public abstract class ExtensionDataTest {
  static final String UNKNOWN_FIELD = "notInTheDescription";

  protected abstract Gson gson();

  protected abstract String modelPackage();

  @TestFactory
  Stream<DynamicTest> readsEachNamedField() throws Exception {
    return samples().entrySet().stream().map(sample -> DynamicTest.dynamicTest(sample.getKey(), () -> {
      Class<?> model = modelOf(sample.getKey());
      Object read = gson().fromJson(sample.getValue(), model);

      JsonObject held = new JsonObject();
      for (Map.Entry<String, Field> field : fieldsOf(model).entrySet()) {
        Object value = field.getValue().get(read);
        // The sample leaves out a field that leads back to a model it is part of.
        if (value != null) {
          held.add(field.getKey(), gson().toJsonTree(value, field.getValue().getGenericType()));
        }
      }
      assertEquals(named(sample.getValue()), named(held));
    }));
  }

  @TestFactory
  Stream<DynamicTest> writesEachNamedFieldOfAnObjectMadeInCode() throws Exception {
    return samples().entrySet().stream().map(sample -> DynamicTest.dynamicTest(sample.getKey(), () -> {
      Class<?> model = modelOf(sample.getKey());
      Object made = allocate(model);
      for (Map.Entry<String, Field> field : fieldsOf(model).entrySet()) {
        JsonElement value = sample.getValue().get(field.getKey());
        field.getValue().set(made, gson().fromJson(value, field.getValue().getGenericType()));
      }

      assertEquals(named(sample.getValue()), named(gson().toJsonTree(made, model)));
    }));
  }

  protected static Map<String, JsonObject> samples() throws Exception {
    Map<String, JsonObject> samples = new LinkedHashMap<>();
    try (Reader json = new InputStreamReader(
        Objects.requireNonNull(ExtensionDataTest.class.getResourceAsStream("/extension-data-samples.json")),
        StandardCharsets.UTF_8)) {
      JsonParser.parseReader(json).getAsJsonObject().entrySet()
          .forEach(sample -> samples.put(sample.getKey(), sample.getValue().getAsJsonObject()));
    }
    assertFalse(samples.isEmpty());
    return samples;
  }

  protected final Class<?> modelOf(String name) throws ClassNotFoundException {
    return Class.forName(modelPackage() + "." + name);
  }

  /** The model's fields by the name each has in JSON. */
  private static Map<String, Field> fieldsOf(Class<?> model) {
    Map<String, Field> fields = new LinkedHashMap<>();
    for (Class<?> type = model; type != null; type = type.getSuperclass()) {
      for (Field field : type.getDeclaredFields()) {
        SerializedName name = field.getAnnotation(SerializedName.class);
        if (name != null) {
          field.setAccessible(true);
          fields.put(name.value(), field);
        }
      }
    }
    return fields;
  }

  /** An empty model, without the constructor: a Kotlin model with a required field has none that takes no value. */
  private static Object allocate(Class<?> model) throws Exception {
    Field unsafe = sun.misc.Unsafe.class.getDeclaredField("theUnsafe");
    unsafe.setAccessible(true);
    return ((sun.misc.Unsafe) unsafe.get(null)).allocateInstance(model);
  }

  /** The JSON without the field no model names, at every depth. */
  private static JsonElement named(JsonElement json) {
    if (json.isJsonArray()) {
      JsonArray items = new JsonArray();
      json.getAsJsonArray().forEach(item -> items.add(named(item)));
      return items;
    }
    if (!json.isJsonObject()) {
      return json;
    }
    JsonObject fields = new JsonObject();
    json.getAsJsonObject().entrySet().stream()
        .filter(field -> !field.getKey().equals(UNKNOWN_FIELD))
        .forEach(field -> fields.add(field.getKey(), named(field.getValue())));
    return fields;
  }
}
