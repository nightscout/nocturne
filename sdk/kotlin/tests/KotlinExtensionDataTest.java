package org.nightscoutfoundation.nocturne;

import com.google.gson.Gson;
import org.nightscoutfoundation.nocturne.infrastructure.Serializer;

public class KotlinExtensionDataTest extends ExtensionDataTest {
  @Override
  protected Gson gson() {
    return Serializer.getGson();
  }

  @Override
  protected String modelPackage() {
    return "org.nightscoutfoundation.nocturne.models";
  }
}
