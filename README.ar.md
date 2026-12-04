<div dir="rtl">

# ModularBlazor.Readers

[English](README.md)

جانب القراءة العام في ModularBlazor: خدمة سحابية مستقلة تقدّم المنشورات **المنشورة** فقط. تغذّيها غرفة الأخبار المحلية
(المُصدِّر `Module.Readers`) في اتجاه واحد عبر وسيط الرسائل. لا تتصل الخدمة بغرفة الأخبار أبدًا، ولا يصل إليها أي محتوى
غير منشور.

| المشروع | وظيفته |
|---|---|
| `src/Readers.Api` | الخدمة: استقبال الأحداث، ونموذج القراءة، والواجهة العامة |
| `src/Readers.Contracts` | صيغة النقل: الغلاف وسجلات `readers.*.v1`. يحتفظ المُصدِّر بنسخته الخاصة |
| `tests/Readers.Api.Tests` | اختبارات على Postgres وRedis وRabbitMQ حقيقية (تحتاج Docker) |
| `playground/` | بيئة تجريبية: الحاويات والجسر وناشر عيّنات بالعربية والإنجليزية |

<div dir="ltr">

```powershell
dotnet test ModularBlazor.Readers.slnx
```

</div>

## البيئة التجريبية

نفّذ كل أمر في طرفية مستقلة من جذر المستودع:

<div dir="ltr">

```powershell
./playground/up.ps1
```

```powershell
./playground/run-api.ps1
```

```powershell
./playground/publish.ps1 demo
```

</div>

ثم افتح `http://demo.localhost:5610/v1/home?culture=ar` (أو `en`). يبقى الموقع الثاني `other.localhost` فارغًا.
الخطوات الأخرى: `publish.ps1 update` (العنوان القديم يردّ 301)، و`rename` (تغيير اسم القسم)، و`unpublish` (يردّ 410).
الخيار `run-api.ps1 -Direct` يتجاوز الجسر ويستهلك من مبادل الوسيط المحلي مباشرة. يكتب `up.ps1` كلمات مرور عشوائية في
`playground/.env` الذي يتجاهله git.

## الواجهة العامة

يُعرف المستأجر من **اسم المضيف** في الطلب (المضيفون المحددون في إعدادات الموقع). ويمكن لخادم (وحدة Site) أن يرسل
`X-Tenant` مع المفتاح المشترك `X-Readers-Key`. طلب `X-Tenant` دون المفتاح الصحيح يردّ `401`، والمضيف المجهول يردّ `404`.

| الطلب | الرد |
|---|---|
| `GET /v1/resolve?path=&culture=` | ‏`200`، أو `301` (عنوان سابق)، أو `410` (أُزيل)، أو `404` |
| `GET /v1/posts/{publicId}?culture=` | المستند بصيغة JSON دون العروض المصيَّرة |
| `GET /v1/posts/{publicId}/html` و`/amp` | العرض المصيَّر، أو `404` إن لم يوجد |
| `GET /v1/home?culture=&take=&cursor=` | قائمة من الأحدث إلى الأقدم؛ `take` من 1 إلى 50 والافتراضي 20 |
| `GET /v1/sections/{id}/posts` و`/v1/topics/{conceptId}/posts` و`/v1/authors/{id}/posts` | بالشكل نفسه |
| `GET /v1/sitemap.xml` و`/v1/news-sitemap.xml` | خريطة الموقع على المضيف الأول؛ خريطة الأخبار تغطي 48 ساعة |
| `GET /health/live` و`/health/ready` | الجاهزية تتطلب Postgres وRedis؛ بغياب الوسيط تكون `Degraded` وتستمر القراءة |

### صيغ القراءة (القياس)

المرحلة F3 من المنسّق المخصّص. قد تعرض صفحة الخبر في الموقع **صيغة** أخرى (عرض صفحة من DynamicFields، `full` أو
`full-{name}`)، وفي وضع الموافقة `measure` من إعدادات الموقع يرسل متصفح القارئ الموافق إشارة واحدة لكل مشاهدة. لا شيء
يعرّف القارئ: لا معرّف ولا ملف تعريف ارتباط، وعنوان العميل لا يُستخدم إلا لحد المعدّل.

| الطلب | الرد |
|---|---|
| `POST /v1/formats/beacon` | بلا مصادقة؛ `text/plain` أو JSON بحجم 1 كيلوبايت على الأكثر: `{publicId, format, device, depthBucket, completed}` (‏`device` هو mobile أو tablet أو desktop؛ و`depthBucket` من 0 لأقل من 25% إلى 4 لنهاية الصفحة). يرد `204` حتى عند تجاهلها (وضع آخر، أو صيغة غير مسموح بها، أو خبر مجهول)، و`400` للطلب المشوَّه، و`429` فوق `Readers:Formats:BeaconsPerMinute` لكل عنوان. المستأجر من اسم المضيف وإلا من `Origin` |
| `GET /v1/formats/aggregates?since=yyyy-MM-dd` | للخوادم فقط (`X-Tenant` مع `X-Readers-Key`). ‏`{minImpressions, items: [{day, kind, category, device, format, impressions, completions, depth[5]}]}` لكل يوم × نوع الخبر × القسم الأساسي × الجهاز × الصيغة، ولا تظهر إلا الصفوف التي بلغت `Readers:Formats:MinImpressions` مشاهدة. القيمة الافتراضية لـ`since` قبل 30 يومًا، و400 يوم على الأكثر |

تُحفظ الصفوف `Readers:Formats:RetentionDays` يومًا. تصل إعدادات الصيغ في `readers.site-settings-changed.v1` بالشكل
`formats: {consent, exploration, allowed}` (والموقع الذي تخلو إعداداته منها لا يُسجَّل له شيء).

دون `culture` تختار لغة المتصفح `Accept-Language` ثم اللغة الافتراضية للموقع. وترجع `ar-EG` إلى `ar`.

### التخزين المؤقت

- قيمة `ETag` هي `"{publicId}-{culture}-{version}"`، ويضاف إليها `.{n}` بعد إعادة التسمية. ويُردّ `304` مع `If-None-Match`.
- ردود طلبات `X-Tenant` خاصة (`private`)، **فلا تمرّرها عبر شبكة توزيع المحتوى (CDN)**.
- مخزن Redis المؤقت مفصول حسب المستأجر. كل تغيير يمسح وسومه ويستدعي `ICdnPurger` (لا يوجد CDN في المرحلة R1).
  يُحفظ طلب المسح مع التغيير نفسه، ويُعاد حتى ينجح، ثم يُنفَّذ مرة ثانية بعد ثوانٍ.

## تطبيق الأحداث

- يُسجَّل معرّف الغلاف في صندوق الوارد ضمن معاملة التغيير نفسها، فلا يؤثر التسليم المكرر.
- لا يُطبَّق التحديث إلا إذا كان إصداره أحدث من المستند المخزن ومن كل إزالة له.
- تُطبَّق الإزالة أيضًا عند **تساوي** الإصدار، حتى لا يضيع طلب سحب محتوى أبدًا. وتبقى الإزالة محفوظة فلا يعيد تحديثٌ
  متأخر المنشورَ، لكن إصدارًا أحدث يعيد نشره. لا يُحتفظ من المستند المزال إلا بعناوينه.
- إعدادات الموقع وإعادة التسمية بلا رقم إصدار: الأحدث في `occurredAt` يغلب.
- لا يمكن لمستأجر الاستيلاء على مضيف يملكه مستأجر آخر.
- الحدث الذي لا يمكن تطبيقه أبدًا يذهب فورًا إلى `readers-api.dead`، وغيره يُعاد ثم يُنقل إليها. وأثناء تعطل قاعدة
  البيانات تنتظر الأحداث في الطابور دون احتساب محاولات.

## الإعدادات والنشر

جدول الإعدادات الكامل في [README.md](README.md#configuration). أهمها: `ConnectionStrings:readers` و`:redis` (مطلوبة)،
و`:rabbitmq`، و`Readers:ServerSecret` (32 حرفًا على الأقل)، و`Readers:Ingest:Exchange` ‏(`readers` خلف الجسر أو
`integration` للربط المباشر). وللصيغ: `Readers:Formats:MinImpressions` ‏(30) و`:RetentionDays` ‏(400) و`:BeaconsPerMinute` ‏(30). **خلف وكيل أو CDN** فعّل `Readers:Proxy:UseForwardedHeaders`، وإلا تشارك جميع القراء حدَّ
عنوان واحد.

### الجسر في الإنتاج

الوصفة في [playground/bridge-setup.sh](playground/bridge-setup.sh):

1. على الوسيط **السحابي**: المبادل `readers` والطابور `readers-api` المربوط بـ`readers.#` (يكفي تشغيل الخدمة مرة)،
   ومستخدم خاص بالجسر لا يملك إلا النشر في `readers`.
2. على الوسيط **المحلي**: طابور دائم `readers-bridge` مربوط بالمبادل `integration` بالمفتاح `readers.#`.
3. أضف ناقلًا (shovel) على الوسيط المحلي من **الطابور** `readers-bridge` إلى المبادل السحابي `readers` مع
   `ack-mode: on-confirm`. الاتصال صادر من الموقع المحلي فقط، واستخدم `amqps://` بين الموقعين.

لا تجعل الناقل يقرأ من المبادل مباشرة، فهو حينئذ يستخدم طابورًا مؤقتًا ويفقد الأحداث المنشورة أثناء انقطاع الوصلة.
وأنشئ الطابور السحابي قبل أول حدث، لأن الوسيط يسقط ما لا يرتبط به طابور. وأبقِ Postgres وRedis والوسيطين بعيدًا عن
الإنترنت العام.

</div>
