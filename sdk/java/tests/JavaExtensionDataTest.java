package org.nightscoutfoundation.nocturne;

import static org.junit.jupiter.api.Assertions.*;

import com.google.gson.Gson;
import com.google.gson.JsonObject;
import java.util.stream.Stream;
import org.junit.jupiter.api.DynamicTest;
import org.junit.jupiter.api.TestFactory;

public class JavaExtensionDataTest extends ExtensionDataTest {
  @Override
  protected Gson gson() {
    return JSON.getGson();
  }

  @Override
  protected String modelPackage() {
    return "org.nightscoutfoundation.nocturne.model";
  }

  @TestFactory
  Stream<DynamicTest> writesUnknownFieldsBack() throws Exception {
    return samples().entrySet().stream().map(sample -> DynamicTest.dynamicTest(sample.getKey(), () -> {
      Class<?> model = modelOf(sample.getKey());
      JsonObject written = gson().toJsonTree(gson().fromJson(sample.getValue(), model), model).getAsJsonObject();
      assertEquals(sample.getValue(), written);
    }));
  }
}
