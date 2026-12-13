CREATE TABLE public."AssessmentItems" (
    "Id" uuid NOT NULL,
    "BindingId" uuid NOT NULL,
    "PaperId" text NOT NULL,
    "Revision" text NOT NULL,
    "Title" text NOT NULL,
    "Number" text NOT NULL,
    "Prompt" text NOT NULL,
    "Full" numeric NOT NULL,
    "Got" numeric NOT NULL,
    "TopicKey" text
);
CREATE TABLE public."ProfileBindings" (
    "Id" uuid NOT NULL,
    "StaffId" uuid NOT NULL,
    "ProfileKey" text NOT NULL,
    "StudentId" uuid NOT NULL,
    "CourseId" uuid NOT NULL
);
ALTER TABLE ONLY public."AssessmentItems"
    ADD CONSTRAINT "PK_AssessmentItems" PRIMARY KEY ("Id");
ALTER TABLE ONLY public."ProfileBindings"
    ADD CONSTRAINT "PK_ProfileBindings" PRIMARY KEY ("Id");
CREATE UNIQUE INDEX "IX_AssessmentItems_BindingId_PaperId_Revision_Number" ON public."AssessmentItems" USING btree ("BindingId", "PaperId", "Revision", "Number");
CREATE INDEX "IX_ProfileBindings_CourseId" ON public."ProfileBindings" USING btree ("CourseId");
CREATE UNIQUE INDEX "IX_ProfileBindings_StaffId_ProfileKey" ON public."ProfileBindings" USING btree ("StaffId", "ProfileKey");
CREATE INDEX "IX_ProfileBindings_StudentId" ON public."ProfileBindings" USING btree ("StudentId");
ALTER TABLE ONLY public."AssessmentItems"
    ADD CONSTRAINT "FK_AssessmentItems_ProfileBindings_BindingId" FOREIGN KEY ("BindingId") REFERENCES public."ProfileBindings"("Id") ON DELETE RESTRICT;
ALTER TABLE ONLY public."ProfileBindings"
    ADD CONSTRAINT "FK_ProfileBindings_Courses_CourseId" FOREIGN KEY ("CourseId") REFERENCES public."Courses"("Id") ON DELETE RESTRICT;
ALTER TABLE ONLY public."ProfileBindings"
    ADD CONSTRAINT "FK_ProfileBindings_Staff_StaffId" FOREIGN KEY ("StaffId") REFERENCES public."Staff"("Id") ON DELETE RESTRICT;
ALTER TABLE ONLY public."ProfileBindings"
    ADD CONSTRAINT "FK_ProfileBindings_Students_StudentId" FOREIGN KEY ("StudentId") REFERENCES public."Students"("Id") ON DELETE RESTRICT;
ALTER TABLE public."LearningEvents"
    ALTER COLUMN "QuestionId" DROP NOT NULL,
    ADD COLUMN "AssessmentItemId" uuid,
    ADD CONSTRAINT "FK_LearningEvents_AssessmentItems_AssessmentItemId"
        FOREIGN KEY ("AssessmentItemId") REFERENCES public."AssessmentItems"("Id") ON DELETE RESTRICT,
    ADD CONSTRAINT "CK_LearningEvents_Source" CHECK (("QuestionId" IS NULL) <> ("AssessmentItemId" IS NULL));
CREATE UNIQUE INDEX "IX_LearningEvents_AssessmentItemId_StudentId_RequestKey"
    ON public."LearningEvents" ("AssessmentItemId", "StudentId", "RequestKey");
